@echo off
chcp 65001 >nul
rem ============================================
rem SkyVoice launcher
rem Fix: x86 dotnet in PATH shadows x64 SDK
rem Usage: double-click or run "run.bat"
rem ============================================
set "PATH=C:\Program Files\dotnet;%PATH%"
dotnet run --project "%~dp0SkyVoice.csproj"
pause
