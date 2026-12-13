$ErrorActionPreference = "Stop"
$OutDir = Join-Path $PSScriptRoot "dist"
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }

dotnet publish "$PSScriptRoot\src\GhostDeck.Helper\GhostDeck.Helper.csproj" -c Release -o $OutDir --no-self-contained
dotnet publish "$PSScriptRoot\src\GhostDeck.Agent\GhostDeck.Agent.csproj" -c Release -o $OutDir --no-self-contained
dotnet publish "$PSScriptRoot\tools\GhostDeck.SimClient\GhostDeck.SimClient.csproj" -c Release -o $OutDir --no-self-contained

Write-Host "Build (.NET 10) for ghost-deck completed cleanly into $OutDir (zero OS side-effects)."
