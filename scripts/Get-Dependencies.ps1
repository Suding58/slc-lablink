[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$vendor = Join-Path $root 'vendor'
New-Item -ItemType Directory -Path $vendor -Force | Out-Null
$packages = @(
    @{
        Name = 'mediamtx'; Asset = 'mediamtx_v1.21.4_windows_amd64.zip'; Executable = 'mediamtx.exe'
        Url = 'https://github.com/bluenviron/mediamtx/releases/download/v1.21.4/mediamtx_v1.21.4_windows_amd64.zip'
        Sha256 = '835645b2700ffce4d2b6cb04bfa0aadce95335da6dfc0d7c2114e6da585734f8'
    },
    @{
        Name = 'ffmpeg'; Asset = 'ffmpeg-9.1-essentials_build.zip'; Executable = 'ffmpeg.exe'
        Url = 'https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip'
        Sha256 = 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
    }
)
foreach ($package in $packages) {
    $archive = Join-Path $vendor $package.Asset
    if (!(Test-Path -LiteralPath $archive) -or (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $package.Sha256) {
        Write-Host "Downloading $($package.Name)..."
        & curl.exe --fail --location --silent --show-error --output $archive $package.Url
        if ($LASTEXITCODE -ne 0) { throw "Download failed for $($package.Name)." }
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $package.Sha256) {
        throw "Invalid checksum for $($package.Name)."
    }
    $destination = Join-Path $vendor $package.Name
    Expand-Archive -LiteralPath $archive -DestinationPath $destination -Force
    if (!(Get-ChildItem -LiteralPath $destination -Recurse -Filter $package.Executable | Select-Object -First 1)) {
        throw "Executable missing for $($package.Name)."
    }
}
Write-Host 'MediaMTX and FFmpeg are ready.'
