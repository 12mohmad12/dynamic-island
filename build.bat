@echo off
setlocal
cd /d "%~dp0"
echo Building Dynamic Island (.NET 10, win-x64)...
echo Checking installed SDKs...
dotnet --list-sdks
if errorlevel 1 goto fail
if not exist "%LOCALAPPDATA%\DynamicIsland\Logs" mkdir "%LOCALAPPDATA%\DynamicIsland\Logs"
if exist "%~dp0app" rmdir /s /q "%~dp0app"
dotnet restore
if errorlevel 1 goto fail
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false -p:DebugType=None -o "%~dp0app"
if errorlevel 1 goto fail
echo.
echo Build complete: %~dp0app\DynamicIsland.exe
echo This is a self-contained Windows x64 build. Windows integration features still require their respective permissions.
echo.
echo Launching Dynamic Island...
if not exist "%~dp0app\DynamicIsland.exe" goto launchfail
start "" "%~dp0app\DynamicIsland.exe"
if errorlevel 1 goto launchfail
echo Launch command sent. If the island does not appear, check:
echo %%LOCALAPPDATA%%\DynamicIsland\Logs\
pause
exit /b 0
:launchfail
echo Could not launch the published executable.
echo Check that app\DynamicIsland.exe exists and inspect the log folder:
echo %%LOCALAPPDATA%%\DynamicIsland\Logs\
pause
exit /b 1
:fail
echo.
echo BUILD FAILED. Copy the complete error output and send it for diagnosis.
pause
exit /b 1
