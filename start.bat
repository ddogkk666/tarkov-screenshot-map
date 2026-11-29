@echo off
rem Old entry point: just launches TarkovMap.exe (tray app that starts the local server and opens the page)
cd /d "%~dp0"
start "" "%~dp0TarkovMap.exe"
