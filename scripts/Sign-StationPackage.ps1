[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Stage,
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$Display
)
$ErrorActionPreference = 'Stop'
# This user-scoped Windows CNG key is deliberately not exportable. Keep the
# build account and machine for future releases signed with this identity.
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Use PowerShell 7 for release signing.' }
$name = 'SLC LabLink Station Releases v1'
if (![System.Security.Cryptography.CngKey]::Exists($name)) {
    $options = [System.Security.Cryptography.CngKeyCreationParameters]::new()
    $options.ExportPolicy = [System.Security.Cryptography.CngExportPolicies]::None
    $options.KeyUsage = [System.Security.Cryptography.CngKeyUsages]::Signing
    $key = [System.Security.Cryptography.CngKey]::Create([System.Security.Cryptography.CngAlgorithm]::ECDsaP256, $name, $options)
} else {
    $key = [System.Security.Cryptography.CngKey]::Open($name)
}
try {
    $signer = [System.Security.Cryptography.ECDsaCng]::new($key)
    $trust = New-Item -ItemType Directory -Path (Join-Path $Stage 'trust') -Force
    $public = $signer.ExportSubjectPublicKeyInfo()
    [IO.File]::WriteAllBytes((Join-Path $trust.FullName 'publisher.key'), $public)
    $fingerprint = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($public))
    Write-Host "SLC publisher key SHA-256 $fingerprint"
    $files = [ordered]@{}
    foreach ($item in @('Classroom.Student.dll','SLC LabLink Student.exe','SLC LabLink Update.exe','ffmpeg.exe','FFmpeg-LICENSE.txt')) {
        $files[$item] = (Get-FileHash -LiteralPath (Join-Path $Stage "payload-Student/$item") -Algorithm SHA256).Hash
    }
    foreach ($path in 'guard/SLC LabLink Student Supervisor.exe','firewall/SLC LabLink Web Filter.exe','update-service/SLC LabLink Update Service.exe') {
        $files[[IO.Path]::GetFileName($path)] = (Get-FileHash -LiteralPath (Join-Path $Stage $path) -Algorithm SHA256).Hash
    }
    $inventory = [ordered]@{Build=$Build;Display=$Display;Files=$files} | ConvertTo-Json -Depth 3 -Compress
    $data = [Text.Encoding]::UTF8.GetBytes($inventory)
    $signature = $signer.SignData($data,[Security.Cryptography.HashAlgorithmName]::SHA256)
    if ($signature.Length -ne 64) { throw 'Invalid signing key' }
    [IO.File]::WriteAllBytes((Join-Path $trust.FullName 'station.signed'),[byte[]]($signature + $data))
} finally {
    if ($signer) { $signer.Dispose() }
    $key.Dispose()
}
