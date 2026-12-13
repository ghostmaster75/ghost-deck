#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="$SCRIPT_DIR/dist"
rm -rf "$OUT_DIR"

dotnet publish "$SCRIPT_DIR/src/GhostDeck.Helper/GhostDeck.Helper.csproj" -c Release -o "$OUT_DIR" --no-self-contained
dotnet publish "$SCRIPT_DIR/src/GhostDeck.Agent/GhostDeck.Agent.csproj" -c Release -o "$OUT_DIR" --no-self-contained
dotnet publish "$SCRIPT_DIR/tools/GhostDeck.SimClient/GhostDeck.SimClient.csproj" -c Release -o "$OUT_DIR" --no-self-contained

echo "Build (.NET 10) for ghost-deck completed cleanly into $OUT_DIR (zero OS side-effects)."
