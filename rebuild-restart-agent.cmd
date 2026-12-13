@echo off
rem Kills the running agent, rebuilds it, then relaunches elevated.
rem Run via: Start-Process cmd.exe -Verb RunAs -ArgumentList '/c','<this file>'
taskkill /F /IM GhostDeck.Agent.exe >nul 2>&1
timeout /t 1 /nobreak >nul
cd /d "C:\Users\ghost\Documents\ghost-deck"
call dotnet build src\GhostDeck.Agent\GhostDeck.Agent.csproj -c Debug --nologo -v q > "%TEMP%\opencode\agent-build.log" 2>&1
cd /d "C:\Users\ghost\Documents\ghost-deck\src\GhostDeck.Agent\bin\Debug\net10.0-windows"
GhostDeck.Agent.exe --no-elevate > agent-out.log 2> agent-err.log
