@echo off
rem Adds the install folder and its tools folder to the system PATH, or removes them.
rem   update-path.bat add
rem   update-path.bat remove
rem The work is done by update-path.ps1, beside this file: see there for why.
if "%~1"=="" (
    echo Usage: %0 [add^|remove]
    exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0update-path.ps1" %1 < nul
exit /b %ERRORLEVEL%
