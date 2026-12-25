@echo off
rem Builds AgentBridge.exe with the C# compiler bundled in Windows (.NET Framework 4.8)
rem   build.cmd [output.exe]      default: build\AgentBridge.exe
rem   build.cmd --defaults-only   only writes src\BuildDefaults.cs
rem Optional private team build: set AB_RELAY_URL and AB_TEAM_CODE first (never printed). Public builds leave them empty.
setlocal
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set ROOT=%~dp0
powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%ROOT%tools\defaults.ps1" -Out "%ROOT%src\BuildDefaults.cs"
if errorlevel 1 (
  echo Gagal menulis BuildDefaults.cs.
  exit /b 1
)
if "%~1"=="--defaults-only" exit /b 0
set OUT=%~1
if "%OUT%"=="" set OUT=%ROOT%build\AgentBridge.exe
for %%I in ("%OUT%") do if not exist "%%~dpI" mkdir "%%~dpI"

"%FW%\csc.exe" /nologo /target:winexe /optimize+ /platform:x64 /warn:4 ^
  /out:"%OUT%" ^
  /win32manifest:"%ROOT%src\app.manifest" /win32icon:"%ROOT%src\AgentBridge.ico" ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Security.dll ^
  /r:"%FW%\WPF\UIAutomationClient.dll" /r:"%FW%\WPF\UIAutomationTypes.dll" /r:"%FW%\WPF\WindowsBase.dll" ^
  "%ROOT%src\*.cs"
if errorlevel 1 (
  echo Build gagal.
  exit /b 1
)
echo Build OK: %OUT%
