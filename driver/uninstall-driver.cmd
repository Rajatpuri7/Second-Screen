@echo off
setlocal
pushd "%~dp0"
echo [Second Screen] Uninstalling SudoVDA Virtual Display Driver...
nefconc.exe --remove-device-node --hardware-id root\sudomaker\sudovda --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318"
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Get-NetFirewallRule -DisplayName 'Second Screen*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue" >nul 2>&1
if /I "%~1"=="--remove-cert" (
    echo [Second Screen] Removing SudoVDA test-signing certificate (3C918FC73525AD8B1521B6DB26B71F694277CC49)...
    certutil -delstore root 3C918FC73525AD8B1521B6DB26B71F694277CC49 >nul 2>&1
    certutil -delstore TrustedPublisher 3C918FC73525AD8B1521B6DB26B71F694277CC49 >nul 2>&1
)
echo [Second Screen] Done.
popd
exit /b 0
