@echo off
set "APP_DIR=%~dp0AudioTray"
title Compilar e Iniciar AudioTray
echo ========================================================
echo    Compilando e Iniciando AudioTray (.NET 10)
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

echo Compilando y publicando AudioTray...
"%DOTNET_CMD%" publish "%APP_DIR%\AudioTray.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "%APP_DIR%\publish"

if errorlevel 1 (
    echo.
    echo [ERROR] Hubo un problema al compilar AudioTray.
    pause
    exit /b 1
)

echo.
echo Iniciando AudioTray...
start "" "%APP_DIR%\publish\AudioTray.exe"
