@echo off
rem Builds NuAudioVbusFix.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem No SDK or download needed. The .exe runs on any 64-bit Windows 10 or 11.
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (echo csc.exe not found at %CSC% & exit /b 1)
if not exist "%~dp0dist" mkdir "%~dp0dist"
"%CSC%" /nologo /target:exe /platform:x64 /optimize+ /debug- /warn:4 /out:"%~dp0dist\NuAudioVbusFix.exe" "%~dp0src\Program.cs"
if errorlevel 1 exit /b 1
echo Built %~dp0dist\NuAudioVbusFix.exe
