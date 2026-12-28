@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0package.ps1"
if errorlevel 1 (
  echo Package build failed.
  exit /b 1
)
