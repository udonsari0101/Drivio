@echo off
setlocal
set "DRIVIO_PORTABLE=1"
set "DRIVIO_DATA_ROOT=%~dp0data"
"%~dp0Drivio.Cli.exe" %*
exit /b %ERRORLEVEL%
