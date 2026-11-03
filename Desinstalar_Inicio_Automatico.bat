@echo off
setlocal
echo =======================================================
echo    Desactivar Inicio Automatico - AudioTray
echo =======================================================
echo.

set "STARTUP_FOLDER=%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup"
set "SHORTCUT_PATH=%STARTUP_FOLDER%\AudioTray.lnk"
set "OLD_SHORTCUT_PATH=%STARTUP_FOLDER%\SpotifyTray.lnk"

if exist "%OLD_SHORTCUT_PATH%" del /f /q "%OLD_SHORTCUT_PATH%"

if exist "%SHORTCUT_PATH%" (
    del /f /q "%SHORTCUT_PATH%"
    echo.
    echo [OK] El inicio automatico de AudioTray ha sido desactivado.
) else (
    echo.
    echo [INFO] AudioTray no estaba configurado para iniciar automaticamente.
)

echo.
pause
