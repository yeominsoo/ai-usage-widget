@echo off
setlocal
set "EXE=%~dp0dist\AiUsageWidget\AiUsageWidget.exe"
if not exist "%EXE%" (
  set "EXE=%~dp0bin\Release\net10.0-windows\AiUsageWidget.exe"
)
if exist "%EXE%" (
  start "" "%EXE%"
) else (
  echo AiUsageWidget.exe not found. Run package.bat or build.bat first.
  pause
)
