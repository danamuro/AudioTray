@echo off
setlocal
echo =======================================================
echo    Desactivar Inicio Automatico - AudioTray
echo =======================================================
echo.

del /f /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\AudioTray.lnk" 2>nul
del /f /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\SpotifyTray.lnk" 2>nul

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference = 'Stop'; " ^
  "$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'; " ^
  "$settings = 'HKCU:\Software\AudioTray'; " ^
  "Remove-ItemProperty -Path $run -Name AudioTray -ErrorAction SilentlyContinue; " ^
  "New-Item -Path $settings -Force | Out-Null; " ^
  "Set-ItemProperty -Path $settings -Name StartupDisabled -Value '1'"

if errorlevel 1 (
    echo.
    echo [ERROR] No se pudo desactivar el inicio automatico.
    pause
    exit /b 1
)

echo.
echo [OK] El inicio automatico de AudioTray ha sido desactivado.

echo.
pause
