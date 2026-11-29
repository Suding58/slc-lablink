[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
foreach ($role in @('Server', 'Teacher', 'Student', 'StudentSetup')) {
    $project = Join-Path $root "src/$role/Classroom.$role.csproj"
    $output = Join-Path $root "app/$role"
    & dotnet publish $project --configuration Release --runtime win-x64 --self-contained false --output $output --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $role." }
}
