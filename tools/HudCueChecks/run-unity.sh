#!/usr/bin/env bash
set -euo pipefail

repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
game=${NUCLEAR_OPTION_GAME_DIR:-"$HOME/.steam/steam/steamapps/common/Nuclear Option"}
plugin="$repo/build-output/plugins/NOVR.dll"
test -f "$plugin"
test -f "$game/NuclearOption.exe"
work=$(mktemp -d "${TMPDIR:-/tmp}/novr-hud-unity.XXXXXXXX")
mkdir -p "$work/player/BepInEx/plugins/NOVR" "$work/results"
for file in NuclearOption.exe UnityPlayer.dll winhttp.dll doorstop_config.ini steam_appid.txt; do
    cp "$game/$file" "$work/player/"
done
for directory in NuclearOption_Data MonoBleedingEdge D3D12; do
    ln -s "$game/$directory" "$work/player/$directory"
done
cp -r "$game/BepInEx/core" "$work/player/BepInEx/"
cp "$plugin" "$work/player/BepInEx/plugins/NOVR/"
sha256sum "$work/player/BepInEx/plugins/NOVR/NOVR.dll" \
    "$game/NuclearOption_Data/Managed/Assembly-CSharp.dll" > "$work/results/input-sha256.txt"
printf 'Unity HUD run %s\n' "$work/results"
cd "$work/player"
# Keep production game files, the normal Wine prefix, and Steam launch options untouched.
cat > "$work/run-player" <<'PLAYER'
#!/usr/bin/env bash
cd "$NOVR_TEST_WORK/player" || exit 1
timeout --kill-after=5s "$NOVR_TEST_TIMEOUT" env \
    WINEPREFIX="$NOVR_TEST_WORK/prefix" WINEDLLOVERRIDES='winhttp=n,b;mscoree,mshtml=' WINEDEBUG=-all \
    NOVR_HUD_RENDER_TEST="Z:$NOVR_TEST_WORK/results" SteamAppId=2168680 SteamGameId=2168680 \
    wine NuclearOption.exe -screen-fullscreen 0 -screen-width 640 -screen-height 480 \
    -force-d3d11 -logFile "Z:$NOVR_TEST_WORK/results/Player.log" \
    > "$NOVR_TEST_WORK/results/wine.log" 2>&1
code=$?
printf '%s\n' "$code" > "$NOVR_TEST_WORK/results/exit-code.txt"
exit "$code"
PLAYER
chmod +x "$work/run-player"
export NOVR_TEST_WORK="$work"
export NOVR_HUD_TEST_PROFILE="${1:-fixture}"
export NOVR_TEST_TIMEOUT=90
if [[ $NOVR_HUD_TEST_PROFILE == mission-hud || $NOVR_HUD_TEST_PROFILE == mission-mesh ||
      $NOVR_HUD_TEST_PROFILE == mission-instruments-mesh || $NOVR_HUD_TEST_PROFILE == mission-canvas-emission ||
      $NOVR_HUD_TEST_PROFILE == mission-canvas-style ]]; then
    NOVR_TEST_TIMEOUT=180
fi
if command -v xvfb-run >/dev/null; then
    xvfb-run -a "$work/run-player" || true
elif command -v kwin_wayland >/dev/null && command -v dbus-run-session >/dev/null; then
    mkdir -p "$work/kwin-config"
    timeout --kill-after=5s "$((NOVR_TEST_TIMEOUT + 20))" env -u DISPLAY -u WAYLAND_DISPLAY \
        XDG_CONFIG_HOME="$work/kwin-config" dbus-run-session -- \
        kwin_wayland --virtual --xwayland --no-lockscreen --no-global-shortcuts --no-kactivities \
        --socket "novr-${work##*.}" --exit-with-session "$work/run-player" \
        > "$work/results/display.log" 2>&1 || true
else
    printf 'The fixture requires xvfb-run or kwin_wayland with a virtual display.\n' >&2
    exit 2
fi
code=1
if [[ -f "$work/results/exit-code.txt" ]]; then
    read -r code < "$work/results/exit-code.txt"
fi
if [[ -f "$work/results/result.txt" ]]; then
    # Keep every capture and log. Only discard runtime files created in this
    # invocation, and only once the isolated Wine player has reported exit.
    if [[ -f "$work/results/exit-code.txt" && ${NOVR_KEEP_TEST_RUNTIME:-0} != 1 ]]; then
        rm -rf -- "${work:?}/prefix" "${work:?}/player" "${work:?}/kwin-config"
    fi
    cat "$work/results/result.txt"
    printf '\n'
else
    printf 'Unity did not report a result. Check Player.log and wine.log in %s.\n' "$work/results" >&2
    exit 1
fi
exit "$code"
