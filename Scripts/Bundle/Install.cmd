@echo off
setlocal
set "SCRIPT_DIR=%~dp0"
set "PS1=%SCRIPT_DIR%Install.ps1"

if not exist "%PS1%" (
    echo [ERROR] Install.ps1 not found next to Install.cmd.
    pause
    exit /b 1
)

set "WAS_ELEVATED=0"
if /i "%~1"=="--elevated" (
    set "WAS_ELEVATED=1"
    shift
)

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath 'cmd.exe' -ArgumentList '/k \"\"%~f0\" --elevated\"' -Verb RunAs"
    exit /b %errorlevel%
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%PS1%" %1 %2 %3 %4
set "RC=%errorlevel%"
if not "%RC%"=="0" (
    echo.
    echo [ERROR] Installation failed with exit code %RC%.
) else (
    echo.
    echo Installation completed successfully.
)
echo.
if "%WAS_ELEVATED%"=="1" (
    echo You can close this window now.
) else (
    pause
)
exit /b %RC%
