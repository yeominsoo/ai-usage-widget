@echo off
setlocal
cd /d "%~dp0"
dotnet build -c Release
if errorlevel 1 (
  echo Build failed.
  pause
  exit /b 1
)
echo Build succeeded: %~dp0bin\Release\net10.0-windows\AiUsageWidget.exe
