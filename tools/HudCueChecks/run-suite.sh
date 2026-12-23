#!/usr/bin/env bash
set -euo pipefail

checks=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repo=$(cd -- "$checks/../.." && pwd)
game=${NUCLEAR_OPTION_GAME_DIR:-"$HOME/.steam/steam/steamapps/common/Nuclear Option"}
export NUCLEAR_OPTION_GAME_DIR="$game"

dotnet build "$repo/NOVR/NOVR.csproj" -c Release -m:1 \
    -p:GameDeployPath= -p:SkipGameLayoutStaging=true -p:NovrDeveloperTools=true

status=0
dotnet run --project "$checks" -c Release -- \
    "$game/NuclearOption_Data/Managed/Assembly-CSharp.dll" \
    "$repo/build-output/plugins/NOVR.dll" || status=1

for profile in fixture-stereo mission-canvas-style; do
    printf '\nRunning %s\n' "$profile"
    bash "$checks/run-unity.sh" "$profile" || status=1
done
exit "$status"
