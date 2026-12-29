@echo off
rem Builds Photo Gallery (quick when nothing changed) and starts it.
rem   PhotoGallery.bat          build, then start (the copy being worked on: a Debug build, titled "(dev)")
rem   PhotoGallery.bat nobuild  start the last build without building
rem   PhotoGallery.bat install  install or update the everyday copy for all your computers, in OneDrive\Apps\Photo Gallery
rem                             (Release, Start menu; see tools\Install.ps1)
setlocal
set "ROOT=%~dp0"
set "PROJECT=%ROOT%src\PhotoGallery.App\PhotoGallery.App.csproj"
set "EXE=%ROOT%src\PhotoGallery.App\bin\Debug\net10.0-windows10.0.26100.0\win-x64\PhotoGallery.exe"

if /i "%~1"=="install" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%tools\Install.ps1"
    if errorlevel 1 pause
    exit /b
)

rem One copy of this build at a time: a running copy's files can't be replaced by a build. The installed copy may be
rem open too; they share the library, and the first one opened does the background work.
powershell -NoProfile -Command "if (Get-Process PhotoGallery -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $env:EXE }) { exit 1 }"
if errorlevel 1 (
    echo Photo Gallery ^(dev^) is already running. Close it first to build and start the latest version.
    timeout /t 5 >nul 2>nul
    exit /b 0
)

if /i "%~1"=="nobuild" if exist "%EXE%" goto run

where dotnet >nul 2>nul
if errorlevel 1 (
    echo The .NET 10 SDK is needed to build Photo Gallery: https://dotnet.microsoft.com/download
    pause
    exit /b 1
)

echo Building Photo Gallery...
dotnet build "%PROJECT%" -c Debug -nologo -v q
if errorlevel 1 (
    echo.
    echo The build failed; see the errors above.
    pause
    exit /b 1
)
if not exist "%EXE%" (
    echo The build finished but %EXE% is missing.
    pause
    exit /b 1
)

:run
echo Starting Photo Gallery...
start "" "%EXE%"
