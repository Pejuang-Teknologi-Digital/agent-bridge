@echo off
rem Builds and runs the test harness (console, no window). Temp homes only.
setlocal enabledelayedexpansion
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set ROOT=%~dp0..\
if not exist "%ROOT%build" mkdir "%ROOT%build"
if not exist "%ROOT%src\BuildDefaults.cs" call "%ROOT%build.cmd" --defaults-only
set FILES=
for %%F in ("%ROOT%src\*.cs") do (
  if /i not "%%~nF"=="Program" set FILES=!FILES! "%%F"
)
"%FW%\csc.exe" /nologo /target:exe /platform:x64 /warn:4 /out:"%ROOT%build\Harness.exe" ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Security.dll ^
  /r:"%FW%\WPF\UIAutomationClient.dll" /r:"%FW%\WPF\UIAutomationTypes.dll" /r:"%FW%\WPF\WindowsBase.dll" ^
  "%~dp0Harness.cs" "%~dp0PrefsSmoke.cs" "%~dp0IslandSmoke.cs" !FILES!
if errorlevel 1 exit /b 1
"%ROOT%build\Harness.exe"
