@echo off
setlocal
cd /d "%~dp0"
set "APP=%~dp0app\DynamicIsland.exe"
set "LOGDIR=%LOCALAPPDATA%\DynamicIsland\Logs"
if not exist "%APP%" (
  echo DynamicIsland.exe was not found.
  echo Run build.bat first.
  pause
  exit /b 1
)
echo Starting: "%APP%"
echo Log folder: "%LOGDIR%"
echo.
start "Dynamic Island" /wait "%APP%"
set "APP_EXIT=%ERRORLEVEL%"
echo.
echo Dynamic Island exited with code %APP_EXIT%.
echo Check the newest log file in:
echo "%LOGDIR%"
pause
exit /b %APP_EXIT%
