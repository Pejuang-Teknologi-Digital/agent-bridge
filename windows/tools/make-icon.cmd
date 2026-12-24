@echo off
rem Regenerates src\AgentBridge.ico from Brand.cs (only needed after changing the mark)
setlocal
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set ROOT=%~dp0..\
if not exist "%ROOT%build" mkdir "%ROOT%build"
if not exist "%ROOT%src\BuildDefaults.cs" call "%ROOT%build.cmd" --defaults-only || exit /b 1
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /main:AgentBridge.MakeIcon /out:"%ROOT%build\MakeIcon.exe" ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Security.dll ^
  "%~dp0MakeIcon.cs" "%ROOT%src\*.cs" || exit /b 1
"%ROOT%build\MakeIcon.exe" "%ROOT%src\AgentBridge.ico"
