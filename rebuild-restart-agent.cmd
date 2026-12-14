@echo off
rem Rebuilds and relaunches the agent. No elevation needed: sensors come from the service.
taskkill /F /IM GhostDeck.Agent.exe >nul 2>&1
timeout /t 1 /nobreak >nul
cd /d "%~dp0"
call dotnet build src\GhostDeck.Agent\GhostDeck.Agent.csproj -c Debug --nologo -v q || exit /b 1
start "" "src\GhostDeck.Agent\bin\Debug\net10.0-windows\GhostDeck.Agent.exe"
