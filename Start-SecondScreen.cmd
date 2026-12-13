@echo off
setlocal
start "" /min powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "%~dp0Launch-SecondScreen.ps1" %*
