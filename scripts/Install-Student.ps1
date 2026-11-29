[CmdletBinding()]
param(
    [string] $Source = $PSScriptRoot,
    [switch] $NoLaunch
)

$ErrorActionPreference = 'Stop'
$sourceFolder = (Resolve-Path -LiteralPath $Source).Path
foreach ($file in 'student.json','Classroom.Student.exe','ffmpeg.exe','hostfxr.dll','WebView2Loader.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $sourceFolder $file) -PathType Leaf)) {
        throw "File missing from the student setup folder: $file"
    }
}
if (Test-Path -LiteralPath (Join-Path $sourceFolder 'credentials.json')) {
    throw 'Select the student folder, not the server folder.'
}
$profileData = [Environment]::GetFolderPath('LocalApplicationData')
if (!$profileData) { throw 'The student must be installed in the Windows user profile.' }
$programs = Join-Path $profileData 'Programs'
$destination = Join-Path $programs 'ClassroomMvpStudent'
foreach ($folder in $programs,$destination) {
    if (Test-Path -LiteralPath $folder) {
        $directory = Get-Item -LiteralPath $folder -Force
        if (!$directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The destination is not a normal folder in this Windows user profile.'
        }
    }
}
if ([string]::Equals($sourceFolder.TrimEnd('\'),$destination.TrimEnd('\'),[StringComparison]::OrdinalIgnoreCase)) {
    throw 'Select the setup folder outside the installed location.'
}
if (Get-Process -Name 'Classroom.Student' -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and [string]::Equals($_.Path,(Join-Path $destination 'Classroom.Student.exe'),[StringComparison]::OrdinalIgnoreCase)
}) { throw 'Close the installed Classroom Student before updating it.' }

New-Item -ItemType Directory -Path $destination -Force | Out-Null
& robocopy.exe $sourceFolder $destination /E /XJ /R:2 /W:1 /NFL /NDL /NP /NJH /NJS /XF Install-Student.cmd Install-Student.ps1
if ($LASTEXITCODE -ge 8) { throw "Copying student files failed ($LASTEXITCODE)." }
$binary = Join-Path $destination 'Classroom.Student.exe'
if (!(Test-Path -LiteralPath $binary -PathType Leaf)) { throw 'Student executable is missing after setup.' }
$shell = New-Object -ComObject WScript.Shell
foreach ($knownFolder in 'Programs','Startup') {
    $folder = [Environment]::GetFolderPath($knownFolder)
    if (!$folder) { throw "Could not find the Windows $knownFolder folder." }
    if (!(Test-Path -LiteralPath $folder)) { New-Item -ItemType Directory -Path $folder -Force | Out-Null }
    $shortcut = $shell.CreateShortcut((Join-Path $folder 'Classroom Student.lnk'))
    $shortcut.TargetPath = $binary
    $shortcut.WorkingDirectory = $destination
    $shortcut.Description = 'Classroom Student'
    $shortcut.Save()
}
Write-Host "Classroom Student installed: $destination"
if (!$NoLaunch) { Start-Process -FilePath $binary -WorkingDirectory $destination }
