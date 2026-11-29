@echo off
setlocal
where pwsh.exe >nul 2>&1
if errorlevel 1 (
  powershell.exe -NoLogo -NoProfile -File "%~dp0scripts\Start-VmServer.ps1"
) else (
  pwsh.exe -NoLogo -NoProfile -File "%~dp0scripts\Start-VmServer.ps1"
)
if errorlevel 1 pause
