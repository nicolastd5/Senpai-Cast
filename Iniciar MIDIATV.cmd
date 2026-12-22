@echo off
title MIDIATV
cd /d "%~dp0"
start "" /b cmd /c "timeout /t 3 /nobreak >nul & start http://localhost:8090"
:run
if not exist "server.mjs" (
  echo [MIDIATV] server.mjs nao encontrado; restaurando do git...
  git restore -- server.mjs
)
node server.mjs
echo [MIDIATV] O servidor parou. Reiniciando em 2 segundos...
timeout /t 2 /nobreak >nul
goto run
