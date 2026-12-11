@echo off
cd /d "%~dp0"
if not exist "bin\Release\net6.0-windows10.0.19041.0\PulseOverlay.exe" (
    echo Building PulseOverlay...
    dotnet build -c Release
)
start "" "bin\Release\net6.0-windows10.0.19041.0\PulseOverlay.exe"
