@echo off
powershell.exe -NoProfile -File "%~dp0Start-LocalPair.ps1" %*
if errorlevel 1 pause
