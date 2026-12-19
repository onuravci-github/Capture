@echo off
rem Capture: release build without test code, then Dist\Capture-<version>-Setup.exe (+ .sha256) with the Creaps Installer.
rem ffmpeg ships inside the Setup from deps\ffmpeg. Double-click to run.
setlocal
cd /d "%~dp0"
echo Packaging Capture...

rem ffmpeg: if deps\ffmpeg is missing, take it from the shared download folder
if not exist "deps\ffmpeg\ffmpeg.exe" if exist "%LOCALAPPDATA%\Creaps\ffmpeg\ffmpeg.exe" (
  xcopy /e /i /y /q "%LOCALAPPDATA%\Creaps\ffmpeg" "deps\ffmpeg" > package.log 2>&1
)
if not exist "deps\ffmpeg\ffmpeg.exe" (
  echo deps\ffmpeg\ffmpeg.exe is missing. Put ffmpeg.exe, ffprobe.exe and their DLLs into deps\ffmpeg.
  goto failed
)

if exist "Dist\publish" rmdir /s /q "Dist\publish"
dotnet publish Capture.csproj -c Release -r win-x64 --self-contained false -p:NoTests=true -p:DebugType=none -o Dist\publish -nologo -v:minimal >> package.log 2>&1 || goto failed

set PACK=%CREAPS_PACK%
if "%PACK%"=="" set PACK=%~dp0..\CreapsInstaller\Dist\creaps-pack.exe
if not exist "%PACK%" (echo creaps-pack.exe not found. Run CreapsInstaller\Package.cmd first, or set CREAPS_PACK. & goto failed)
"%PACK%" Installer\manifest.json --out Dist >> package.log 2>&1 || goto failed

echo.
echo DONE: Dist\Capture-0.0.1-Setup.exe
goto end
:failed
echo.
echo FAILED - see package.log
if not "%NOPAUSE%"=="1" pause
exit /b 1
:end
if not "%NOPAUSE%"=="1" pause
exit /b 0
