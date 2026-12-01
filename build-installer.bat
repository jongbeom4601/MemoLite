@echo off
setlocal
cd /d "%~dp0"
rem Usage: build-installer.bat [version]
set "APP_VERSION=%~1"
if "%APP_VERSION%"=="" set "APP_VERSION=1.0.0"
set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not exist "%ISCC%" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not exist "%ISCC%" goto missing_inno
rem A folder of its own: no leftover files, and the app may stay open.
if exist "artifacts\setup-app" rmdir /s /q "artifacts\setup-app"
dotnet publish "src\MemoLite\MemoLite.csproj" -c Release -p:Platform=x64 -r win-x64 --self-contained true -o "artifacts\setup-app" --nologo
if errorlevel 1 exit /b 1
if not exist "artifacts\setup-app\App.xbf" goto missing_resources
if not exist "artifacts\setup-app\MainWindow.xbf" goto missing_resources
if not exist "artifacts\setup-app\MemoLite.pri" goto missing_resources
"%ISCC%" /Qp "/DAppVersion=%APP_VERSION%" "installer\MemoLite.iss"
if errorlevel 1 exit /b 1
echo.
echo Ready: artifacts\MemoLite-Setup.exe
exit /b 0

:missing_inno
echo ERROR: Inno Setup 6 is required: winget install JRSoftware.InnoSetup
exit /b 1

:missing_resources
echo ERROR: Required WinUI resources are missing from the published application.
exit /b 1
