@echo off
cd /d "%~dp0"
if exist "%~dp0publish\AudioTray.exe" (
    cd /d "%~dp0publish"
    start "" "%~dp0publish\AudioTray.exe"
) else if exist "%~dp0AudioTray.exe" (
    start "" "%~dp0AudioTray.exe"
) else if exist "%~dp0bin\Release\net10.0-windows10.0.19041.0\win-x64\AudioTray.exe" (
    cd /d "%~dp0bin\Release\net10.0-windows10.0.19041.0\win-x64"
    start "" "%~dp0bin\Release\net10.0-windows10.0.19041.0\win-x64\AudioTray.exe"
) else (
    echo [!] No se encontro el archivo ejecutable AudioTray.exe.
    echo Por favor ejecuta Compilar_e_Iniciar.bat primero.
    pause
)
