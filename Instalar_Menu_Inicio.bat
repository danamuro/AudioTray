@echo off
setlocal
echo =======================================================
echo    Agregar AudioTray al Menu Inicio de Windows
echo =======================================================
echo.

set "PROGRAMS_FOLDER=%APPDATA%\Microsoft\Windows\Start Menu\Programs"
set "SHORTCUT_PATH=%PROGRAMS_FOLDER%\AudioTray.lnk"
set "EXE_PATH=%~dp0publish\AudioTray.exe"
set "WORK_DIR=%~dp0publish"

if not exist "%EXE_PATH%" (
    if exist "%~dp0AudioTray.exe" (
        set "EXE_PATH=%~dp0AudioTray.exe"
        set "WORK_DIR=%~dp0"
    ) else (
        echo [!] No se encontro AudioTray.exe.
        echo Por favor ejecuta Compilar_e_Iniciar.bat primero.
        echo.
        pause
        exit /b 1
    )
)

echo Creando acceso directo en el Menu Inicio de Windows...

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ws = New-Object -ComObject WScript.Shell; " ^
  "$s = $ws.CreateShortcut('%SHORTCUT_PATH%'); " ^
  "$s.TargetPath = '%EXE_PATH%'; " ^
  "$s.WorkingDirectory = '%WORK_DIR%'; " ^
  "$s.IconLocation = '%EXE_PATH%,0'; " ^
  "$s.Description = 'AudioTray - Control Global de Audio en Segundo Plano'; " ^
  "$s.Save()"

if exist "%SHORTCUT_PATH%" (
    echo.
    echo [OK] Listo! AudioTray ya aparece en el Menu Inicio y en la busqueda de Windows.
) else (
    echo.
    echo [ERROR] No se pudo crear el acceso directo.
)

echo.
pause
