@echo off
setlocal
pushd "%~dp0"
echo [Second Screen] Installing SudoVDA Virtual Display Driver...
certutil -addstore -f root "sudovda.cer" >nul 2>&1
certutil -addstore -f TrustedPublisher "sudovda.cer" >nul 2>&1
nefconc.exe --remove-device-node --hardware-id root\sudomaker\sudovda --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318" >nul 2>&1
nefconc.exe --create-device-node --class-name Display --class-guid "4D36E968-E325-11CE-BFC1-08002BE10318" --hardware-id root\sudomaker\sudovda
nefconc.exe --install-driver --inf-path "SudoVDA.inf"
if %errorlevel% neq 0 (
    echo [Second Screen] Driver installation failed. Please run as Administrator.
    popd
    exit /b 1
)
echo [Second Screen] Configuring scoped LocalSubnet Windows Firewall rules (TCP 47890-47899, UDP 47891, UDP 5353)...
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='SilentlyContinue'; Get-NetFirewallRule | Where-Object { ($_.Name -like '*Query User*powershell.exe' -or $_.Name -like '*Query User*SecondScreen.exe') -and $_.Action -eq 'Block' -and $_.Direction -eq 'Inbound' } | Remove-NetFirewallRule -ErrorAction SilentlyContinue; $k='HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules'; $p=Get-ItemProperty -Path $k; foreach($r in $p.PSObject.Properties){ if(($r.Name -like '*Query User*powershell.exe' -or $r.Name -like '*Query User*SecondScreen.exe') -and ($r.Value -is [string]) -and $r.Value -match 'Action=Block' -and $r.Value -match 'Profile=Private'){ Remove-ItemProperty -Path $k -Name $r.Name -ErrorAction SilentlyContinue } }; Get-NetFirewallRule -DisplayName 'Second Screen*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue; New-NetFirewallRule -DisplayName 'Second Screen TCP (LAN)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 47890-47899 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null; New-NetFirewallRule -DisplayName 'Second Screen Discovery UDP (LAN)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 47891 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null; New-NetFirewallRule -DisplayName 'Second Screen mDNS UDP (LAN)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 5353 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null" >nul 2>&1
echo [Second Screen] SudoVDA driver and LAN firewall rules configured successfully!
popd
exit /b 0
