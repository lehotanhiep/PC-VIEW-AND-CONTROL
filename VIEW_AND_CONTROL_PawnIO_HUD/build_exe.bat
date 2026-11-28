@echo off
title Build VIEW & CONTROL EXE (PawnIO + HUD)
echo ========================================================
echo   Building VIEW & CONTROL.exe (Admin + PawnIO)...
echo ========================================================
dotnet publish CleanFanControl.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist
if %errorlevel% neq 0 (
    echo [ERROR] Build failed! Check .NET 8 SDK.
    pause
    exit /b %errorlevel%
)
echo.
echo [SUCCESS] EXE ready at: dist\VIEW ^& CONTROL.exe
echo Opening dist folder...
start "" "%~dp0dist"
pause
