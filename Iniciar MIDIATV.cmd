@echo off
title MIDIATV
cd /d "%~dp0"
start "" /b cmd /c "timeout /t 3 /nobreak >nul & start http://localhost:8090"
node server.mjs
pause
