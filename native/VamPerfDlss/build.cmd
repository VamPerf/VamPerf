@echo off
rem NVIDIA's DLSS SDK stays outside the repo (licence: never committed); set DLSS_SDK to override the default location
if "%DLSS_SDK%"=="" set DLSS_SDK=%~dp0..\..\dlss_sdk
call "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d %~dp0
cl /nologo /O2 /MT /LD /EHsc /I "%DLSS_SDK%\include" VamPerfDlss.cpp /Fe:VamPerfDlss.dll /link /NOLOGO /LIBPATH:"%DLSS_SDK%\lib\Windows_x86_64\x64"
