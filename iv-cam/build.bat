@echo off
setlocal
cd /d "%~dp0"

set CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo ERROR: csc.exe was not found. .NET Framework 4 is required to build.
    pause
    exit /b 1
)

"%CSC%" /nologo /optimize /warn:4 /target:exe /out:"IV-CAM PTZ Controller.exe" /r:System.dll "IvCam.cs"
if errorlevel 1 (
    echo.
    echo Build failed.
    exit /b 1
)

echo Built: %~dp0IV-CAM PTZ Controller.exe
echo Type the camera IP on the top line. VISCA is TCP port 5500.
pause
