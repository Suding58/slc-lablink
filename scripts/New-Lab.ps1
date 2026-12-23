[CmdletBinding()]
param(
    [string] $Origin = 'http://127.0.0.1:5078',
    [ValidateRange(1,100)] [int] $Stations = 2,
    [string] $Lab
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$Lab) { $Lab = Join-Path $root 'lab' }
$Lab = [System.IO.Path]::GetFullPath($Lab)
$server = Join-Path $root 'app/Server/Classroom.Server.exe'
if (!(Test-Path -LiteralPath $server)) { throw 'Build the package first or use the published pilot archive.' }
& $server --initialize $Lab $Origin $Stations
if ($LASTEXITCODE -ne 0) { throw 'Could not initialize the lab.' }
Write-Host 'The generated passwords are in credentials.json. Keep that file on the server.'
