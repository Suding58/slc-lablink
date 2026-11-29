@echo off
setlocal
if not exist "%~dp0lab-vm\teacher.json" (
  echo Teacher configuration lab-vm\teacher.json is missing.
  pause
  exit /b 1
)
start "" "%~dp0app\Teacher\Classroom.Teacher.exe" "%~dp0lab-vm\teacher.json"
