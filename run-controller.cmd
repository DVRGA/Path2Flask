@echo off
setlocal
title Path2Flask - controller mode (PadBridge + flask loop)
rem ============================================================================
rem  Path2Flask controller-mode launcher
rem
rem  Starts PadBridge (ViGEm virtual Xbox 360 pad, XInput slot 0) and then the
rem  Path2Flask run loop. Order matters: the virtual pad must take slot 0, so
rem  the physical controller must be OFF when the bridge starts.
rem ============================================================================

set "ROOT=%~dp0"
set "FLASK=%ROOT%src\bin\Release\net8.0\Path2Flask.exe"
set "BRIDGE_DIR=%ROOT%bridge\bin\Release\net8.0"
set "BRIDGE=%BRIDGE_DIR%\PadBridge.exe"

if not exist "%FLASK%" (
  echo [x] Path2Flask.exe not found: "%FLASK%"
  echo     Run build.cmd first.
  pause
  exit /b 1
)

rem --- 1) PadBridge -----------------------------------------------------------
tasklist /FI "IMAGENAME eq PadBridge.exe" 2>NUL | find /I "PadBridge.exe" >NUL
if errorlevel 1 (
  if not exist "%BRIDGE%" (
    echo [x] PadBridge.exe not found: "%BRIDGE%"
    echo     Build it: cd bridge ^&^& dotnet build -c Release
    pause
    exit /b 1
  )
  echo [1/2] PadBridge is not running.
  echo       TURN YOUR CONTROLLER OFF now, then press any key.
  pause >NUL
  echo       Starting PadBridge ^(virtual pad takes XInput slot 0^)...
  start "PadBridge" /D "%BRIDGE_DIR%" "%BRIDGE%"
  timeout /t 2 /nobreak >NUL
  echo       Now TURN YOUR CONTROLLER BACK ON ^(it becomes slot 1 and is mirrored^).
) else (
  echo [1/2] PadBridge already running - skipping.
)

rem --- 2) Path2Flask loop ------------------------------------------------------
echo [2/2] Starting Path2Flask (Ctrl+C to stop)...
cd /d "%ROOT%src\bin\Release\net8.0"
"%FLASK%" run

endlocal
