@echo off
setlocal
cd /d "%~dp0"

set "ROOT=%~dp0"
set "PROJ=%ROOT%src\Relicable\Relicable.csproj"
set "OUT=%ROOT%src\Relicable\bin\Release"
set "BIN=%ROOT%bin"
set "DEVHOOK=%APPDATA%\XIVLauncherCN\addon\Hooks\dev\"

echo ========================================
echo  Relicable local build
echo ========================================

where dotnet >nul 2>nul
if errorlevel 1 (
    echo [ERROR] dotnet not found. Install the .NET 10 SDK.
    pause
    exit /b 1
)

if not exist "%PROJ%" (
    echo [ERROR] Project not found: %PROJ%
    pause
    exit /b 1
)

if not exist "%DEVHOOK%Dalamud.dll" (
    echo [ERROR] CN Dalamud dev hook not found:
    echo         %DEVHOOK%
    pause
    exit /b 1
)

echo [1/3] Building Release...
rem Forward slashes keep the trailing separator safe inside a quoted MSBuild property.
set "DEVHOOK_FWD=%DEVHOOK:\=/%"
dotnet build "%PROJ%" -c Release -p:Platform=x64 -p:DalamudLibPath="%DEVHOOK_FWD%"
if errorlevel 1 (
    echo.
    echo [ERROR] Build failed.
    pause
    exit /b 1
)

if not exist "%OUT%\Relicable.dll" (
    echo [ERROR] Build output missing: %OUT%\Relicable.dll
    pause
    exit /b 1
)

echo [2/3] Updating bin...
if exist "%BIN%" rmdir /s /q "%BIN%"
mkdir "%BIN%"
copy /y "%OUT%\Relicable.dll" "%BIN%\" >nul
if errorlevel 1 goto :copy_failed
copy /y "%OUT%\Relicable.json" "%BIN%\" >nul
if errorlevel 1 goto :copy_failed
copy /y "%OUT%\Relicable.deps.json" "%BIN%\" >nul
if errorlevel 1 goto :copy_failed
copy /y "%OUT%\ECommons.dll" "%BIN%\" >nul
if errorlevel 1 goto :copy_failed
xcopy /e /i /y "%OUT%\Data" "%BIN%\Data" >nul
if errorlevel 1 goto :copy_failed

echo [3/3] Done.
echo.
echo Output: %BIN%
echo You can point Dalamud's Dev Plugin Locations at this bin folder.
echo.
pause
exit /b 0

:copy_failed
echo.
echo [ERROR] Failed to copy build output into bin.
pause
exit /b 1
