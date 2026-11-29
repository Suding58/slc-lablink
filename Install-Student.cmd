@echo off
setlocal
set "log=%TEMP%\Classroom.StudentUpdate.log"
echo Updating Classroom Student. This can take a few minutes.
"%~dp0Classroom.StudentUpdate.exe" > "%log%" 2>&1
set "result=%errorlevel%"
type "%log%"
echo.
echo Installer exit code: %result%
echo Log file: %log%
pause
exit /b %result%
