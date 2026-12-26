@echo off
title Senpai Cast
cd /d "%~dp0"
start "" /b cmd /c "timeout /t 3 /nobreak >nul & start http://localhost:8090"
netstat -ano | findstr "LISTENING" | findstr ":8410" >nul || start "Castor media" /min node_modules\.bin\castor.cmd media-server
netstat -ano | findstr "LISTENING" | findstr ":8091" >nul || start "Castor api" /min node_modules\.bin\castor.cmd api-server
:run
if not exist "server.mjs" (
  echo [Senpai Cast] server.mjs nao encontrado; restaurando do git...
  git restore -- server.mjs
)
node server.mjs
echo [Senpai Cast] O servidor parou. Reiniciando em 2 segundos...
timeout /t 2 /nobreak >nul
goto run
