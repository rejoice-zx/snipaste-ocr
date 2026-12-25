@echo off
if not exist "%~dp0SnipasteOcr.exe" (
  echo SnipasteOcr.exe not found. Build it first:
  echo   powershell.exe -NoProfile -File "%~dp0build.ps1"
  pause
  exit /b 1
)
start "" "%~dp0SnipasteOcr.exe" --hotkey
