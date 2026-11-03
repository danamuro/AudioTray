@echo off
setlocal
echo =======================================================
echo    Configurar Inicio Automatico con Windows - AudioTray
echo =======================================================
echo.

set "VBS_SCRIPT=%~dp0launch.vbs"
set "STARTUP_FOLDER=%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup"
set "SHORTCUT_PATH=%STARTUP_FOLDER%\AudioTray.lnk"
set "ICON_PATH=%~dp0publish\AudioTray.exe"
if exist "%~dp0AudioTray.exe" set "ICON_PATH=%~dp0AudioTray.exe"

set "OLD_SHORTCUT_PATH=%STARTUP_FOLDER%\SpotifyTray.lnk"
if exist "%OLD_SHORTCUT_PATH%" del /f /q "%OLD_SHORTCUT_PATH%"

echo Creando acceso directo en la carpeta de Inicio de Windows...

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ws = New-Object -ComObject WScript.Shell; " ^
  "$s = $ws.CreateShortcut('%SHORTCUT_PATH%'); " ^
  "$s.TargetPath = 'wscript.exe'; " ^
  "$s.Arguments = '\"%VBS_SCRIPT%\"'; " ^
  "$s.WorkingDirectory = '%~dp0'; " ^
  "$s.IconLocation = '%ICON_PATH%,0'; " ^
  "$s.Description = 'AudioTray - Control Global de Audio en Segundo Plano'; " ^
  "$s.Save()"

if exist "%SHORTCUT_PATH%" (
    echo.
    echo [OK] !Listo! AudioTray ahora se iniciara automaticamente cada vez que enciendas tu laptop.
) else (
    echo.
    echo [ERROR] No se pudo crear el acceso directo.
)

echo.
pause
