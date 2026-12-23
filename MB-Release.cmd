@echo off
setlocal
pushd "%~dp0" || exit /b 1
powershell.exe -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0tools\Release-MBlox.ps1"
set "result=%ERRORLEVEL%"
popd
if not "%result%"=="0" echo Release stopped. See the error above.
pause
exit /b %result%
