@echo off
setlocal
cd /d "%~dp0"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo .NET 10 SDK was not found. Install the .NET 10 SDK or use PharmacyPOS-Setup.exe from GitHub Releases.
    pause
    exit /b 1
)

dotnet build PharmacyPOS.sln --configuration Release
if errorlevel 1 (
    echo PharmacyPOS build failed. Review the build errors above.
    pause
    exit /b 1
)

start "PharmacyPOS Control Server" "%~dp0src\POS.ServerApp\bin\Release\net10.0-windows\POS.ServerApp.exe"
exit /b 0
