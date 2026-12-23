@echo off
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
set "APP=%~dp0..\ZooStepConverter"
"%CSC%" /nologo /codepage:65001 /out:"%~dp0Tests.exe" /r:System.Security.dll /r:System.Drawing.dll "%~dp0Tests.cs" /recurse:"%APP%\BusinessLogic\*.cs" /recurse:"%APP%\DataAccess\*.cs"
if errorlevel 1 exit /b 1
"%~dp0Tests.exe"
exit /b %ERRORLEVEL%
