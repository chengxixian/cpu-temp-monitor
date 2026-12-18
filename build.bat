@echo off
setlocal
chcp 65001 >nul

rem 使用 Windows 自带的 .NET Framework 编译器，无需安装 SDK
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo [ERROR] csc.exe not found. Windows .NET Framework 4.x is required.
    exit /b 1
)

set "ROOT=%~dp0"
if not exist "%ROOT%dist" mkdir "%ROOT%dist"

echo Building with %CSC%
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 ^
  /out:"%ROOT%dist\CpuTempMonitor.exe" ^
  /win32icon:"%ROOT%assets\app.ico" ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Management.dll ^
  "%ROOT%src\Program.cs"

if errorlevel 1 (
    echo.
    echo [BUILD FAILED]
    exit /b 1
)

echo.
echo [BUILD OK] -^> dist\CpuTempMonitor.exe
for %%F in ("%ROOT%dist\CpuTempMonitor.exe") do echo Size: %%~zF bytes