@echo off
rem Builds TaskbarNet.exe in this folder, the installer and the portable zip in dist\, and runs the
rem self-test. Close a meter that is running from this folder first (Windows cannot replace a running
rem program). To install the new build, run dist\TaskbarNet-Setup.exe.
cd /d "%~dp0"
set "LOG=%~dp0build-test.log"
echo === %date% %time% === > "%LOG%"
echo Building... >> "%LOG%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Build.ps1" >> "%LOG%" 2>&1
if errorlevel 1 goto failed
echo BUILD OK >> "%LOG%"
start /wait "" "%~dp0TaskbarNet.exe" --self-test "%~dp0preview.png"
rem Not inside brackets: there Windows would fill in the result from before the test.
set "RESULT=%errorlevel%"
echo SELFTEST_EXIT=%RESULT% >> "%LOG%"
goto done
:failed
set "RESULT=1"
echo BUILD FAILED >> "%LOG%"
:done
type "%LOG%"
echo.
echo Done. You can close this window.
pause
exit /b %RESULT%
