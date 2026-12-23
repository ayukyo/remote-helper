@echo off
setlocal
set "RH_ROOT=%~dp0"
set "RH_EXE=%RH_ROOT%dist\win-x64\RemoteHelper.exe"

if exist "%RH_EXE%" goto run

where dotnet >nul 2>nul
if errorlevel 1 (
  echo RemoteHelper is not built yet and the .NET 10 SDK was not found.
  echo Download the RemoteHelper-win-x64 artifact from GitHub Actions, extract it, then run the single RemoteHelper.exe directly.
  pause
  exit /b 1
)

echo Building RemoteHelper for the first time...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%RH_ROOT%scripts\build.ps1" -Task Publish
if errorlevel 1 (
  echo Build failed. See the messages above.
  pause
  exit /b 1
)

:run
start "" "%RH_EXE%"
exit /b 0
