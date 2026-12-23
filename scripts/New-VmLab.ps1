[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ipaddress] $ServerAddress,
    [ValidateRange(1,100)] [int] $Stations = 2,
    [ValidateRange(1025,65535)] [int] $Port = 5078
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$lab = Join-Path $root 'lab-vm'
if (Test-Path -LiteralPath $lab) { throw 'The lab-vm configuration already exists.' }
if ($ServerAddress.AddressFamily -ne [System.Net.Sockets.AddressFamily]::InterNetwork -or
    !(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $ServerAddress.ToString() -ErrorAction SilentlyContinue)) {
    throw 'Specify the IPv4 address assigned to the host-only adapter on this computer.'
}
$pending = Join-Path $root ('vm-config-' + [guid]::NewGuid().ToString('N') + '.staging')
$origin = 'https://{0}:{1}' -f $ServerAddress,$Port
& (Join-Path $PSScriptRoot 'New-Lab.ps1') -Origin $origin -Stations $Stations -Lab $pending

$caKey = [Security.Cryptography.RSA]::Create(2048)
$serverKey = [Security.Cryptography.RSA]::Create(2048)
try {
    $signHash = [Security.Cryptography.HashAlgorithmName]::SHA256
    $signPadding = [Security.Cryptography.RSASignaturePadding]::Pkcs1
    $ca = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Classroom Pilot CA', $caKey, $signHash, $signPadding)
    $server = [Security.Cryptography.X509Certificates.CertificateRequest]::new("CN=$ServerAddress", $serverKey, $signHash, $signPadding)
    $ca.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true,$true,0,$true))
    $ca.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new('KeyCertSign,CrlSign',$true))
    $server.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false,$false,0,$true))
    $server.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new('DigitalSignature,KeyEncipherment',$true))
    $usages = [Security.Cryptography.OidCollection]::new()
    [void]$usages.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.1'))
    $server.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usages,$true))
    $altNames = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $altNames.AddIpAddress($ServerAddress)
    $server.CertificateExtensions.Add($altNames.Build())
    $notBefore = [DateTimeOffset]::UtcNow.AddMinutes(-10)
    $rootCert = $ca.CreateSelfSigned($notBefore, $notBefore.AddDays(92))
    $serial = [Security.Cryptography.RandomNumberGenerator]::GetBytes(16)
    $publicCert = $server.Create($rootCert, $notBefore, $notBefore.AddDays(90), $serial)
    $privateCert = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::CopyWithPrivateKey($publicCert,$serverKey)
    try {
        $pin = $publicCert.GetCertHashString($signHash)
        $password = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
        $chain = [Security.Cryptography.X509Certificates.X509Certificate2Collection]::new()
        [void]$chain.Add($privateCert)
        $rootPublic = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificate($rootCert.RawData)
        [void]$chain.Add($rootPublic)
        [IO.File]::WriteAllBytes((Join-Path $pending 'server.pfx'), $chain.Export('Pfx',$password))
        [IO.File]::WriteAllText((Join-Path $pending 'certificate-password.txt'), $password)
        [IO.File]::WriteAllText((Join-Path $pending 'pilot-ca.pem'), $rootPublic.ExportCertificatePem())
        $rootPublic.Dispose()
    }
    finally {
        $privateCert.Dispose()
        $publicCert.Dispose()
        $rootCert.Dispose()
    }
}
finally {
    $caKey.Dispose()
    $serverKey.Dispose()
}
foreach ($configFile in Get-ChildItem -LiteralPath $pending -File -Filter '*.json' | Where-Object Name -Match '^(teacher|pc(0[1-9]|[1-9][0-9]|100))\.json$') {
    $configuration = Get-Content -LiteralPath $configFile.FullName -Raw | ConvertFrom-Json
    $configuration.certificateSha256 = $pin
    if ($configFile.Name -eq 'teacher.json') {
        $configuration.ffmpeg = '../vendor/ffmpeg/ffmpeg.exe'
        $configuration.localHost = @{
            serverExecutable = '../app/Server/Classroom.Server.exe'
            serverConfig = 'server.json'
            certificatePasswordFile = 'certificate-password.txt'
            mediaExecutable = '../vendor/mediamtx/mediamtx.exe'
            mediaConfig = '../config/mediamtx.yaml'
        }
    }
    else { $configuration.gdiCapture = $true }
    $configuration | ConvertTo-Json | Set-Content -LiteralPath $configFile.FullName -Encoding utf8NoBOM
}
if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($pending)) -ne $root -or
    [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($lab)) -ne $root) {
    throw 'Invalid lab path.'
}
Move-Item -LiteralPath $pending -Destination $lab
Write-Host "Pilot configured at $origin"
