@echo off
chcp 65001 >nul
title Mo cong Wi-Fi / LAN cho VT3 CyberZone

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo [CANH BAO] Can chay file nay bang quyen Administrator!
    echo Hay bam chuot phai vao file -^> Run as administrator.
    echo.
    pause
    exit /b 1
)

echo Dang mo cong Windows Firewall cho VT3 CyberZone (Mang Private)...
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "if (-not (Get-NetFirewallRule -DisplayName 'VT3 CyberZone API' -ErrorAction SilentlyContinue)) { New-NetFirewallRule -DisplayName 'VT3 CyberZone API' -Direction Inbound -Protocol TCP -LocalPort 5121 -Action Allow -Profile Private,Domain | Out-Null };" ^
  "if (-not (Get-NetFirewallRule -DisplayName 'VT3 CyberZone LAN Discovery' -ErrorAction SilentlyContinue)) { New-NetFirewallRule -DisplayName 'VT3 CyberZone LAN Discovery' -Direction Inbound -Protocol UDP -LocalPort 51220 -Action Allow -Profile Private,Domain | Out-Null };"

echo.
echo [OK] Da mo cong TCP 5121 (API) va UDP 51220 (Tu dong do tim Wi-Fi)!
echo Bay gio cac may cung Wi-Fi se tu dong tim thay va ket noi vao may nay.
echo.
pause
