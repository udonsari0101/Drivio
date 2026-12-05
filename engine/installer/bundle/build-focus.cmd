@echo off
setlocal
if not "%~1"=="-" (
    call "%~1\Common7\Tools\VsDevCmd.bat" -no_logo -arch=%~2 -host_arch=x64
    if errorlevel 1 exit /b 1
)
pushd "%~3" || exit /b 1
cl /nologo /std:c++17 /MT /O1 /EHsc /W4 /WX /LD /external:I"%~4" /external:I"%~5" /external:W0 "%~dp0SetupFocus.cpp" user32.lib /link /OUT:Drivio.SetupFocus.dll
exit /b %ERRORLEVEL%
