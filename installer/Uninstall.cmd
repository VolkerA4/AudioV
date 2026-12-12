@echo off
rem Double-click to remove Audio V. It opens an administrator PowerShell window that stays open.
setlocal
set "SCRIPT=%~dp0Uninstall.ps1"
if not exist "%SCRIPT%" (
  echo Uninstall.ps1 was not found next to this file.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','\"%SCRIPT%\"'"
if errorlevel 1 (
  echo.
  echo Could not start the elevated uninstaller. Right-click Uninstall.cmd and choose "Run as administrator".
  pause
)
