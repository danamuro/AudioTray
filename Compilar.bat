@echo off
cd /d "%~dp0"
title Compilar AudioTray
echo ========================================================
echo    Compilando AudioTray (.NET 10)
echo ========================================================
echo.

set "DOTNET_CMD=dotnet"
where dotnet >nul 2>&1
if errorlevel 1 (
    if exist "%USERPROFILE%\.dotnet\dotnet.exe" (
        set "DOTNET_CMD=%USERPROFILE%\.dotnet\dotnet.exe"
    ) else (
        echo [!] No se encontro el SDK de .NET.
        pause
        exit /b 1
    )
)

echo Cerrando instancias previas de AudioTray si estan activas...
taskkill /F /IM AudioTray.exe >nul 2>&1
timeout /t 1 /nobreak >nul

echo Compilando y publicando AudioTray como ejecutable unico...
"%DOTNET_CMD%" publish AudioTray.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish

if errorlevel 1 (
    echo.
    echo [ERROR] Hubo un problema al compilar AudioTray.
    pause
    exit /b 1
)

echo.
echo ========================================================
echo    Compilacion de AudioTray completada con exito!
echo ========================================================
echo El ejecutable actualizado se encuentra en la carpeta 'publish\'.
echo Puedes iniciarlo ejecutando 'Iniciar.bat'.
echo.
pause
