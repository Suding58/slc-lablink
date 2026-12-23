@echo off
setlocal
title SLC LabLink - Update Service check
echo SLC LabLink - local update check (read only)
echo Run on the affected station using its usual Windows account.
echo.
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference='Stop';" ^
  "$dir=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'SLC LabLink Update Service';" ^
  "$svc=Get-Service -Name SLCLabLinkUpdate -ErrorAction SilentlyContinue;" ^
  "if ($svc) { Write-Host 'Service       :' $svc.Status '/' $svc.StartType } else { Write-Host 'Service       : Not found or inaccessible' };" ^
  "$files=(Test-Path -LiteralPath (Join-Path $dir 'publisher.key')) -and (Test-Path -LiteralPath (Join-Path $dir 'SLC LabLink Update Service.exe'));" ^
  "Write-Host 'Service files :' $files;" ^
  "$account='Unknown'; try { $sid=[IO.File]::ReadAllText((Join-Path $dir 'account.sid')).Trim(); $account=if($sid -eq [Security.Principal.WindowsIdentity]::GetCurrent().User.Value){'Match'}else{'Mismatch'} } catch {};" ^
  "Write-Host 'Account       :' $account;" ^
  "$busy=Test-Path -LiteralPath (Join-Path $dir 'transaction'); Write-Host 'Transaction   :' $busy;" ^
  "$pipe='Unknown'; try { $pipe=[IO.Directory]::GetFiles('\\.\pipe\', 'SLC.LabLink.Update.v1').Length -gt 0 } catch {};" ^
  "Write-Host 'Pipe present  :' $pipe;" ^
  "$log=Join-Path $env:LOCALAPPDATA 'SLC LabLink\Logs\Student\updater.jsonl';" ^
  "Write-Host 'Updater log   :' (Test-Path -LiteralPath $log); Write-Host '';" ^
  "if ($busy) { Write-Host 'BUSY - Wait for the current update to finish. Do not remove files.' }" ^
  "elseif (!$svc -or !$files -or $account -eq 'Unknown') { Write-Host 'REPAIR - Open Setup and choose Repair for the user station.' }" ^
  "elseif ($account -eq 'Mismatch') { Write-Host 'ACCOUNT - Use the Windows account registered during setup.' }" ^
  "elseif ($svc.Status -ne 'Running') { Write-Host 'STOPPED - Check SLC LabLink Update Service in services.msc.' }" ^
  "elseif ($pipe -ne $true) { Write-Host 'PIPE - Wait 15 seconds and recheck. If unchanged, repair the user station.' }" ^
  "else { Write-Host 'PRESENT - Service and pipe found. Retry a single station and check the updater log.' }"
if errorlevel 1 echo Unable to complete all checks. Please check services.msc.
echo.
if /i not "%~1"=="--no-pause" pause
endlocal
