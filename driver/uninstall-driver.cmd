@echo off
:: SPDX-License-Identifier: MIT
setlocal
pushd "%~dp0"
"%SystemRoot%\System32\fltmc.exe" >nul 2>&1
if %errorlevel% neq 0 (
    echo [Second Screen] Administrator privileges are required. Right-click and choose Run as administrator.
    popd
    exit /b 1
)
echo [Second Screen] Uninstalling SudoVDA Virtual Display Driver...
"%~dp0nefconc.exe" --remove-device-node --hardware-id root\sudomaker\sudovda --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -Command "Get-NetFirewallRule -DisplayName 'Second Screen*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue" >nul 2>&1
if /I "%~1"=="--remove-cert" (
    echo [Second Screen] Removing SudoVDA test-signing certificate (3C918FC73525AD8B1521B6DB26B71F694277CC49)...
    "%SystemRoot%\System32\certutil.exe" -delstore root 3C918FC73525AD8B1521B6DB26B71F694277CC49 >nul 2>&1
    "%SystemRoot%\System32\certutil.exe" -delstore TrustedPublisher 3C918FC73525AD8B1521B6DB26B71F694277CC49 >nul 2>&1
)
echo [Second Screen] Done.
popd
exit /b 0
