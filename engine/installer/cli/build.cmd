@echo off
setlocal
if not "%~1"=="-" (
    call "%~1\Common7\Tools\VsDevCmd.bat" -no_logo -arch=%~2 -host_arch=x64
    if errorlevel 1 exit /b 1
)
pushd "%~3" || exit /b 1
cl /nologo /std:c++17 /MT /O1 /EHsc /W4 /WX /LD "%~dp0PlanPath.cpp" msi.lib advapi32.lib /link /OUT:Drivio.PathPlan.dll
if errorlevel 1 exit /b 1
cl /nologo /std:c++17 /MT /O1 /EHsc /W4 /WX "%~dp0Launcher.cpp" advapi32.lib /link /OUT:drivio.exe
exit /b %ERRORLEVEL%
