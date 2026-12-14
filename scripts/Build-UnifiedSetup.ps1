[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Staging,
    [Parameter(Mandatory)] [string] $Output,
    [Parameter(Mandatory)] [string] $Dependencies,
    [string] $Version,
    [string] $LanBuildVersion,
    [switch] $ReuseClients
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$release = [xml](Get-Content -LiteralPath (Join-Path $root 'src/Directory.Build.props') -Raw)
$defaults = $release.Project.PropertyGroup
if (!$Version) { $Version = $defaults.Version }
if (!$LanBuildVersion -and $Version -eq $defaults.Version) { $LanBuildVersion = $defaults.LanBuildVersion.InnerText }
if ($Version -notmatch '^\d+\.\d+\.\d+$' -or $LanBuildVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw 'Specify a three-part public Version and a three-part LanBuildVersion.'
}
$stage = [IO.Path]::GetFullPath($Staging)
$target = [IO.Path]::GetFullPath($Output)
$dependencyRoot = (Resolve-Path -LiteralPath $Dependencies).Path
$names = @{ Server = 'SLC LabLink Server'; Teacher = 'SLC LabLink Teacher'; Student = 'SLC LabLink Student';
    UpdateService = 'SLC LabLink Update Service';
    StudentGuard = 'SLC LabLink Student Supervisor'; WebFirewall = 'SLC LabLink Web Filter'; Setup = 'SLC LabLink Setup' }
New-Item -ItemType Directory -Path $stage,$target -Force | Out-Null
function Publish([string]$Name,[string]$Destination,[switch]$VersionMarker) {
    $parameters = @('publish',(Join-Path $root "src/$Name/Classroom.$Name.csproj"),'-c','Release','-r','win-x64',
        '--self-contained','true',"-p:Version=$Version","-p:LanBuildVersion=$LanBuildVersion",'-p:DebugType=None','-p:DebugSymbols=false',
        '-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true',
        '--nologo','-o',$Destination)
    if ($VersionMarker) { $parameters += '-p:KeepLanVersionAssembly=true' }
    if ($Name -eq 'StudentGuard') { $parameters += "-p:FileVersion=$LanBuildVersion.0" }
    & dotnet @parameters
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $Name." }
    Move-Item -LiteralPath (Join-Path $Destination "Classroom.$Name.exe") -Destination (Join-Path $Destination ($names[$Name] + '.exe')) -Force
}
Publish 'Server' (Join-Path $stage 'payload-Server')
foreach ($role in 'Teacher','Student') {
    $rollup = Join-Path $stage "payload-$role"
    if (!$ReuseClients -or !(Test-Path -LiteralPath (Join-Path $rollup ($names[$role] + '.exe')))) {
        Publish $role $rollup -VersionMarker
    } else {
        $application = Get-Item -LiteralPath (Join-Path $rollup ($names[$role] + '.exe'))
        $assembly = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $rollup "Classroom.$role.dll"))
        if ($application.VersionInfo.FileVersion -ne "$Version.0" -or $assembly.Version.ToString(3) -ne $LanBuildVersion) {
            throw "Staged client does not match the public version and LAN build: $role."
        }
    }
}
Publish 'StudentGuard' (Join-Path $stage 'guard')
Publish 'WebFirewall' (Join-Path $stage 'firewall')
Publish 'UpdateService' (Join-Path $stage 'update-service')
$teacher = Join-Path $stage 'payload-Teacher'
$student = Join-Path $stage 'payload-Student'
$server = Join-Path $stage 'payload-Server'
$stationUpdater = Join-Path $stage 'station-updater'
$updaterArgs = @('publish',(Join-Path $root 'src/UnifiedSetup/Classroom.Setup.csproj'),'-c','Release','-r','win-x64',
    '--self-contained','true','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true',
    '-p:StationUpdater=true',"-p:Version=$Version","-p:LanBuildVersion=$LanBuildVersion",
    '-p:DebugType=None','-p:DebugSymbols=false','--nologo','-o',$stationUpdater)
& dotnet @updaterArgs
if ($LASTEXITCODE -ne 0) { throw 'Build failed for the station LAN updater.' }
Copy-Item -LiteralPath (Join-Path $stationUpdater 'Classroom.Setup.exe') -Destination (Join-Path $student 'SLC LabLink Update.exe') -Force
$media = Join-Path $stage 'media'
$bundle = Join-Path $stage 'embedded'
New-Item -ItemType Directory -Path $media,$bundle -Force | Out-Null
$ffmpeg = Get-ChildItem -LiteralPath (Join-Path $dependencyRoot 'ffmpeg') -Filter ffmpeg.exe -Recurse | Select-Object -First 1
$mediamtx = Join-Path $dependencyRoot 'mediamtx'
Copy-Item -LiteralPath $ffmpeg.FullName -Destination $teacher -Force
Copy-Item -LiteralPath $ffmpeg.FullName -Destination $student -Force
$ffmpegLicense = Join-Path (Split-Path -Parent $ffmpeg.DirectoryName) 'LICENSE'
Copy-Item -LiteralPath $ffmpegLicense -Destination (Join-Path $teacher 'FFmpeg-LICENSE.txt') -Force
Copy-Item -LiteralPath $ffmpegLicense -Destination (Join-Path $student 'FFmpeg-LICENSE.txt') -Force
Copy-Item -LiteralPath (Join-Path $mediamtx 'mediamtx.exe'),(Join-Path $mediamtx 'LICENSE'),(Join-Path $root 'config/mediamtx.yaml') -Destination $media -Force

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$chunkSource = Join-Path $PSScriptRoot 'BundleChunks.cs'
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    Add-Type -Path $chunkSource -ReferencedAssemblies 'System.IO.Compression.dll'
} else {
    Add-Type -Path $chunkSource
}
function Write-ApplicationBundle($rootsByRole) {
    $manifest = [ordered]@{}
    $stored = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $packedFiles = @{}
    $stream = [IO.File]::Create((Join-Path $bundle 'applications.zip'))
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$true)
        try {
            foreach ($role in $rootsByRole.GetEnumerator()) {
                $files = [ordered]@{}
                foreach ($rootEntry in $role.Value.GetEnumerator()) {
                    foreach ($source in [IO.Directory]::EnumerateFiles($rootEntry.Value,'*',[IO.SearchOption]::AllDirectories)) {
                        $relative = $source.Substring($rootEntry.Value.Length + 1).Replace('\','/')
                        if ($relative.EndsWith('.pdb') -or $relative -like 'Microsoft.Web.WebView2.*.xml') { continue }
                        if ($role.Key -eq 'student' -and ($relative -like 'extension/*' -or
                            $relative -like 'Classroom.BrowserHost*' -or $relative -like 'SLC LabLink Browser Host*')) {
                            throw "Staging contains retired browser extension files: $source. Build in a fresh staging directory."
                        }
                        if ($relative -match '(^|/)System\.Private\.CoreLib\.dll$') {
                            throw "Staging contains an older unpacked runtime: $source. Build in a fresh staging directory."
                        }
                        $id = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
                        if (!$packedFiles.ContainsKey($id)) {
                            if ($relative -like 'SLC LabLink *.exe') {
                                $packedFiles[$id] = [SlcBundleChunks]::Store($source, $archive, $stored)
                            } else {
                                $packedFiles[$id] = [string[]]@($id)
                                if ($stored.Add($id)) {
                                    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$source,$id,[IO.Compression.CompressionLevel]::Optimal) | Out-Null
                                }
                            }
                        }
                        $files.Add($rootEntry.Key + $relative, $packedFiles[$id])
                    }
                }
                $manifest.Add($role.Key, $files)
            }
        } finally { $archive.Dispose() }
    } finally { $stream.Dispose() }
    [IO.File]::WriteAllText((Join-Path $bundle 'applications.json'), ($manifest | ConvertTo-Json -Depth 5 -Compress))
}
& (Join-Path $PSScriptRoot 'Sign-StationPackage.ps1') -Stage $stage -Build $LanBuildVersion -Display $Version
Write-ApplicationBundle ([ordered]@{
    teacher = [ordered]@{ 'Teacher/'=$teacher; 'Server/'=$server; 'Media/'=$media }
    student = @{ ''=$student }
    support = [ordered]@{ 'guard/'=(Join-Path $stage 'guard'); 'firewall/'=(Join-Path $stage 'firewall')
        'update-service/'=(Join-Path $stage 'update-service'); 'trust/'=(Join-Path $stage 'trust') }
})
$setupArgs = @('publish',(Join-Path $root 'src/UnifiedSetup/Classroom.Setup.csproj'),'-c','Release','-r','win-x64',
    '--self-contained','true','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true',
    "-p:PayloadRoot=$bundle","-p:Version=$Version","-p:LanBuildVersion=$LanBuildVersion",
    '-p:DebugType=None','-p:DebugSymbols=false','--nologo','-o',$target)
& dotnet @setupArgs
if ($LASTEXITCODE -ne 0) { throw 'Build failed for SLC LabLink Setup.' }
Move-Item -LiteralPath (Join-Path $target 'Classroom.Setup.exe') -Destination (Join-Path $target ($names.Setup + '.exe')) -Force
