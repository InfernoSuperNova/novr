#!/usr/bin/env bash
# Optional offline English chat speech for NOVR under Proton.
set -euo pipefail
game=${1:-"${NUCLEAR_OPTION_GAME_DIR:-$HOME/.steam/steam/steamapps/common/Nuclear Option}"}
game=$(realpath -- "$game")
dest="$game/BepInEx/NOVR-Piper"
if [[ ! -f "$game/BepInEx/plugins/NOVR/NOVR.dll" || -e "$dest" ]]; then
    echo "Install NOVR first and move any existing NOVR-Piper folder aside." >&2
    exit 1
fi
work=$(mktemp -d "$game/BepInEx/.piper.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
cd "$work"
model=https://huggingface.co/rhasspy/piper-voices/resolve/main/en/en_US/lessac/medium/en_US-lessac-medium.onnx
curl -fsSL -o piper.zip https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip
curl -fsSL -o voice.onnx "$model"
curl -fsSL -o voice.onnx.json "$model.json"
sha256sum -c <<'HASHES'
f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea  piper.zip
5efe09e69902187827af646e1a6e9d269dee769f9877d17b16b1b46eeaaf019f  voice.onnx
efe19c417bed055f2d69908248c6ba650fa135bc868b0e6abb3da181dab690a0  voice.onnx.json
HASHES
unzip -q piper.zip
mv voice.onnx voice.onnx.json piper/
mv -T piper "$dest"
echo "Installed Piper in $dest"
