[CmdletBinding()]
param(
    [string] $Lab,
    [string] $MediaAddress
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$Lab) { $Lab = Join-Path $root 'lab' }
$labPath = (Resolve-Path -LiteralPath $Lab).Path
$configPath = Join-Path $labPath 'server.json'
$config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
$origin = [uri] $config.origin
$media = Get-ChildItem -LiteralPath (Join-Path $root 'vendor/mediamtx') -Recurse -Filter mediamtx.exe | Select-Object -First 1
if (!$media) { throw 'Run Get-Dependencies.ps1 first.' }
if (!$MediaAddress) {
    if (!$origin.IsLoopback) { throw 'Supply -MediaAddress with the server IPv4 address on the classroom LAN.' }
    $MediaAddress = '127.0.0.1'
}
$address = [System.Net.IPAddress]::None
if (![System.Net.IPAddress]::TryParse($MediaAddress, [ref]$address) -or
    $address.AddressFamily -ne [System.Net.Sockets.AddressFamily]::InterNetwork -or
    $address.Equals([System.Net.IPAddress]::Any)) {
    throw 'MediaAddress must be a specific IPv4 address.'
}
if ($origin.Scheme -eq 'https' -and !(Test-Path -LiteralPath (Join-Path $labPath $config.certificate))) {
    throw 'Place the trusted TLS certificate at the path configured in server.json.'
}
$mediaConfig = Join-Path $root 'config/mediamtx.yaml'
$env:CLASSROOM_CONFIG = $configPath
$env:MTX_WEBRTCADDITIONALHOSTS = $address.ToString()
$env:MTX_WEBRTCLOCALUDPADDRESS = $address.ToString() + ':8189'
$child = $null
try {
    $mediaProcess = @{
        FilePath = $media.FullName; ArgumentList = ('"{0}"' -f $mediaConfig); WindowStyle = 'Hidden'; PassThru = $true
        RedirectStandardOutput = (Join-Path $labPath 'media.stdout.log')
        RedirectStandardError = (Join-Path $labPath 'media.stderr.log')
    }
    $child = Start-Process @mediaProcess
    Start-Sleep -Milliseconds 350
    if ($child.HasExited) { throw 'MediaMTX could not start. See media.stdout.log and media.stderr.log.' }
    Write-Host ('Starting ' + $origin.AbsoluteUri + ' · media UDP ' + $address.ToString() + ':8189')
    & (Join-Path $root 'app/Server/Classroom.Server.exe')
    if ($LASTEXITCODE -ne 0) { throw 'The server stopped with an error.' }
}
finally {
    if ($child -and !$child.HasExited) { Stop-Process -InputObject $child -ErrorAction SilentlyContinue }
}
