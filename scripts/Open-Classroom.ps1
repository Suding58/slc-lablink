[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Teacher','Student')] [string] $Role,
    [Parameter(Mandatory)] [string] $ConfigFile
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$configuration = (Resolve-Path -LiteralPath $ConfigFile).Path
$config = Get-Content -Raw -LiteralPath $configuration | ConvertFrom-Json
if (!$config.ffmpeg) {
    $ffmpeg = Get-ChildItem -LiteralPath (Join-Path $root 'vendor/ffmpeg') -Recurse -Filter ffmpeg.exe | Select-Object -First 1
    if (!$ffmpeg) { throw 'Run Get-Dependencies.ps1 first.' }
    $env:CLASSROOM_FFMPEG = $ffmpeg.FullName
}
Start-Process -FilePath (Join-Path $root "app/$Role/Classroom.$Role.exe") -ArgumentList ('"{0}"' -f $configuration)
