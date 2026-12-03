@echo off
rem Builds TaskbarNet.exe in this folder and runs its self-test. It does not touch the meter you are
rem running; use Install.bat to put a new build into C:\Portable Program Files\TaskbarNet.
cd /d "%~dp0"
set "LOG=%~dp0build-test.log"
echo === %date% %time% === > "%LOG%"
echo Building... >> "%LOG%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build.ps1" >> "%LOG%" 2>&1
if errorlevel 1 (
  echo BUILD FAILED >> "%LOG%"
) else (
  echo BUILD OK >> "%LOG%"
  start /wait "" "%~dp0TaskbarNet.exe" --self-test "%~dp0preview.png"
  echo SELFTEST_EXIT=%errorlevel% >> "%LOG%"
)
type "%LOG%"
echo.
echo Done. You can close this window.
pause
