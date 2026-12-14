@echo off
setlocal
echo =======================================================
echo    Configurar Inicio Automatico con Windows - AudioTray
echo =======================================================
echo.

set "APP_EXE=%~dp0AudioTray.exe"
if not exist "%APP_EXE%" set "APP_EXE=%~dp0AudioTray\publish\AudioTray.exe"
if not exist "%APP_EXE%" set "APP_EXE=%~dp0AudioTray\AudioTray.exe"

if not exist "%APP_EXE%" (
    echo [ERROR] No se encontro AudioTray.exe. Ejecuta Compilar_e_Iniciar.bat primero.
    pause
    exit /b 1
)

del /f /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\AudioTray.lnk" 2>nul
del /f /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\SpotifyTray.lnk" 2>nul

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference = 'Stop'; " ^
  "$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'; " ^
  "$settings = 'HKCU:\Software\AudioTray'; " ^
  "New-Item -Path $run -Force | Out-Null; " ^
  "New-Item -Path $settings -Force | Out-Null; " ^
  "Remove-ItemProperty -Path $settings -Name StartupDisabled -ErrorAction SilentlyContinue; " ^
  "Set-ItemProperty -Path $run -Name AudioTray -Value ([char]34 + $env:APP_EXE + [char]34)"

if not errorlevel 1 (
    echo.
    echo [OK] !Listo! AudioTray ahora se iniciara automaticamente cada vez que enciendas tu laptop.
) else (
    echo.
    echo [ERROR] No se pudo configurar el inicio automatico.
)

echo.
pause
