@echo off
:: SPDX-License-Identifier: MIT
setlocal
pushd "%~dp0"
"%SystemRoot%\System32\fltmc.exe" >nul 2>&1
if %errorlevel% neq 0 (
    echo [Second Screen] Administrator privileges are required.
    popd
    exit /b 1
)
echo [Second Screen] Configuring scoped LocalSubnet firewall rules...
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='SilentlyContinue'; Get-NetFirewallRule | Where-Object { ($_.Name -like '*Query User*powershell.exe' -or $_.Name -like '*Query User*SecondScreen.exe') -and $_.Action -eq 'Block' -and $_.Direction -eq 'Inbound' -and ($_.Profile -eq 'Private' -or $_.Profile -eq 'Domain') } | Remove-NetFirewallRule -ErrorAction SilentlyContinue; $k='HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules'; $p=Get-ItemProperty -Path $k; foreach($r in $p.PSObject.Properties){ if(($r.Name -like '*Query User*powershell.exe' -or $r.Name -like '*Query User*SecondScreen.exe') -and ($r.Value -is [string]) -and $r.Value -match 'Action=Block' -and ($r.Value -match 'Profile=Private' -or $r.Value -match 'Profile=Domain') -and ($r.Value -notmatch 'Profile=Public')){ Remove-ItemProperty -Path $k -Name $r.Name -ErrorAction SilentlyContinue } }; Get-NetFirewallRule -DisplayName 'Second Screen*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue; New-NetFirewallRule -DisplayName 'Second Screen TCP (LAN)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 47890-47899 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null; New-NetFirewallRule -DisplayName 'Second Screen TCP (USB Wired)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 47890-47899 -RemoteAddress LocalSubnet -InterfaceType Wired -Profile Public | Out-Null; New-NetFirewallRule -DisplayName 'Second Screen Discovery UDP (LAN)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 47891 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null; New-NetFirewallRule -DisplayName 'Second Screen mDNS UDP (LAN)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 5353 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null; Get-NetAdapter | Where-Object { $_.Status -eq 'Up' -and ($_.InterfaceDescription -match 'Remote NDIS|RNDIS|USB NCM|USBNCM|CDC NCM|Apple Mobile Device Ethernet') -and ($_.InterfaceDescription -notmatch 'Wireless|Wi-Fi|WiFi|WLAN|GbE|Gigabit|Dock|802\.11') } | ForEach-Object { Set-NetConnectionProfile -InterfaceIndex $_.ifIndex -NetworkCategory Private -ErrorAction SilentlyContinue; Set-NetIPInterface -InterfaceIndex $_.ifIndex -InterfaceMetric 500 -ErrorAction SilentlyContinue }" >nul 2>&1
popd
exit /b 0
