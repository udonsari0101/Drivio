@echo off
setlocal
set "DRIVIO_PORTABLE=1"
set "DRIVIO_DATA_ROOT=%~dp0data"
start "" "%~dp0Drivio.App.exe" %*
