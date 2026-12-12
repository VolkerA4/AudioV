@echo off
rem Double-click to install Audio V. It opens an administrator PowerShell window that stays open.
rem (Install.ps1 does the work; this launcher just starts it with the right permissions.)
setlocal
set "SCRIPT=%~dp0Install.ps1"
if not exist "%SCRIPT%" (
  echo Install.ps1 was not found next to this file. Extract the whole zip first.
  pause
  exit /b 1
)
echo Starting the Audio V installer. Windows will ask for administrator permission...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File','\"%SCRIPT%\"'"
if errorlevel 1 (
  echo.
  echo Could not start the elevated installer. Right-click Install.cmd and choose "Run as administrator".
  pause
)
