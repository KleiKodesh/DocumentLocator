@echo off
setlocal

set EXE=%~dp0DocumentLocator.Service\bin\Debug\DocumentLocator.Service.exe
if not exist "%EXE%" set EXE=%~dp0DocumentLocator.Service\bin\Release\DocumentLocator.Service.exe

if not exist "%EXE%" (
    echo ERROR: DocumentLocator.Service.exe not found.
    echo Build the solution first.
    pause
    exit /b 1
)

echo Stopping service via pipe (no elevation needed)...
"%EXE%" --pipe-stop
timeout /t 2 /nobreak >nul

echo Uninstalling service (requires elevation)...
powershell -Command "Start-Process -FilePath '%EXE%' -ArgumentList '--uninstall' -Verb RunAs -Wait"

echo.
echo Done. Service uninstalled.
pause
