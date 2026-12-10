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

"%CSC%" /nologo /optimize /warn:4 /target:exe /out:"UDP Room Client.exe" /r:System.dll /r:System.Core.dll RoomClient.cs
if errorlevel 1 (
    echo.
    echo Build failed.
    exit /b 1
)

echo Built: %~dp0UDP Room Client.exe
echo Copy "UDP Room Client.exe" to a USB drive and run it there.
pause
