@echo off
rem LingServe: starts the engine hidden if it is not running, then opens the control panel.
setlocal
set ROOT=%~dp0
tasklist /FI "IMAGENAME eq lingserved.exe" 2>nul | find /I "lingserved.exe" >nul
if errorlevel 1 start "" /min "%ROOT%bin\lingserved.exe"
set LING=
for %%C in ("%ROOT%..\ling\target\release\ling.exe") do if exist "%%~C" set "LING=%%~C"
if not defined LING set LING=ling
cd /d "%ROOT%"
"%LING%" run --interp ling\main.ling %* > "%ROOT%lingserve.log" 2>&1
