@echo off
rem Capture: builds the app into the App\ folder. Double-click to run.
rem Works even while Capture is running (the running exe is renamed to .old). Output: build.log
setlocal
cd /d "%~dp0"
set LOG=%~dp0build.log
echo Building Capture... > "%LOG%"
echo Building Capture...

if exist "App\Capture.exe" (
  del /q "App\Capture.old.exe" >nul 2>&1
  ren "App\Capture.exe" "Capture.old.exe" >nul 2>&1
)

dotnet build Capture.csproj -c Release -o App -nologo -v:minimal %* >> "%LOG%" 2>&1
if errorlevel 1 goto fail

rem ffmpeg: copy deps\ffmpeg next to the exe if present (otherwise the app downloads it)
if exist "deps\ffmpeg\ffmpeg.exe" if not exist "App\ffmpeg\ffmpeg.exe" (
  xcopy /e /i /y /q "deps\ffmpeg" "App\ffmpeg" >> "%LOG%" 2>&1
)

echo.
echo DONE: App\Capture.exe
echo DONE >> "%LOG%"
if not "%NOPAUSE%"=="1" pause
exit /b 0

:fail
echo.
echo ERROR: build failed. See build.log
if exist "App\Capture.old.exe" if not exist "App\Capture.exe" ren "App\Capture.old.exe" "Capture.exe" >nul 2>&1
if not "%NOPAUSE%"=="1" pause
exit /b 1
