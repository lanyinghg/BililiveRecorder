@echo off
setlocal

set "SCRIPT_DIR=%~dp0"
set "APP_DIR=%~1"
if "%APP_DIR%"=="" set "APP_DIR=D:\BililiveRecorder-v2.20.0-Shell-win-x64\BililiveRecorder-v2.20.0-Shell-win-x64"

if not exist "%APP_DIR%\host\BililiveRecorder.Core.dll" (
    echo [ERROR] host dir not found: "%APP_DIR%\host"
    exit /b 1
)

if exist "%SCRIPT_DIR%src\original\BililiveRecorder.Core.dll" (
    set "PATCH_SRC=%SCRIPT_DIR%src\original"
) else (
    set "PATCH_SRC=%APP_DIR%\host"
)

call :stage_check || exit /b 1
call :stage_build_mod || exit /b 1
call :stage_build_patcher || exit /b 1
call :stage_patch || exit /b 1
call :stage_deps || exit /b 1
call :stage_deploy || exit /b 1

echo.
echo BUILD OK: %SCRIPT_DIR%runtime\host
exit /b 0

:stage_check
echo [1/6] check dotnet ...
where dotnet >nul 2>nul
if errorlevel 1 (
    echo [ERROR] dotnet not found. Install .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0
    exit /b 1
)
dotnet --version
exit /b 0

:stage_build_mod
echo [2/6] build CookiePool ...
dotnet build "%SCRIPT_DIR%src\CookiePool\CookiePool.csproj" -c Release -v q --nologo -p:HostDir="%APP_DIR%\host"
if errorlevel 1 (
    echo [ERROR] CookiePool build failed
    exit /b 1
)
exit /b 0

:stage_build_patcher
echo [3/6] build Patcher ...
dotnet build "%SCRIPT_DIR%src\Patcher\Patcher.csproj" -c Release -v q --nologo
if errorlevel 1 (
    echo [ERROR] Patcher build failed
    exit /b 1
)
exit /b 0

:stage_patch
echo [4/6] patch assemblies ...
if not exist "%SCRIPT_DIR%build\tmp" mkdir "%SCRIPT_DIR%build\tmp"
dotnet "%SCRIPT_DIR%src\Patcher\bin\Release\net8.0\Patcher.dll" "%PATCH_SRC%" "%SCRIPT_DIR%build\tmp" "%SCRIPT_DIR%src\CookiePool\bin\Release\net8.0\BililiveRecorder.CookiePool.dll"
if errorlevel 1 (
    echo [ERROR] patching failed - host version must be 2.20.0
    exit /b 1
)
exit /b 0

:stage_deps
echo [5/6] patch deps.json ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%build\patchdeps.ps1" -Src "%SCRIPT_DIR%src\original\BililiveRecorder.Cli.deps.json" -Dst "%SCRIPT_DIR%build\tmp\BililiveRecorder.Cli.deps.json"
if errorlevel 1 (
    echo [ERROR] deps.json patch failed
    exit /b 1
)
exit /b 0

:stage_deploy
echo [6/6] copy to runtime\host ...
if not exist "%SCRIPT_DIR%runtime\host" mkdir "%SCRIPT_DIR%runtime\host"
copy /Y "%SCRIPT_DIR%build\tmp\BililiveRecorder.Core.dll" "%SCRIPT_DIR%runtime\host\" >nul
copy /Y "%SCRIPT_DIR%build\tmp\BililiveRecorder.Web.dll" "%SCRIPT_DIR%runtime\host\" >nul
copy /Y "%SCRIPT_DIR%build\tmp\BililiveRecorder.CookiePool.dll" "%SCRIPT_DIR%runtime\host\" >nul
copy /Y "%SCRIPT_DIR%build\tmp\BililiveRecorder.Cli.deps.json" "%SCRIPT_DIR%runtime\host\" >nul
exit /b 0
