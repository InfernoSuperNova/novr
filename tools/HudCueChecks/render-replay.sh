#!/usr/bin/env bash
# Usage: render-replay.sh Q-4D.novrflight new-output-directory [--entry seconds --exit seconds]
# Entry/exit are simulation seconds. Defaults match the recorded Inverno canyon sortie.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
input=$(realpath "$1")
mkdir "$2"
out=$(realpath "$2")
shift 2
python3 "$here/prepare-replay.py" "$input" "$out/poses.bin" "$@"
export NOVR_HUD_WORK_BASE="$out" NOVR_REPLAY_INPUT="$out/poses.bin"
export NOVR_PERF_WIDTH=2560 NOVR_PERF_HEIGHT=1440 NOVR_HUD_TEST_FPS=60
export NOVR_REPLAY_PORT=${NOVR_REPLAY_PORT:-31677}
unset NOVR_REPLAY_FRAMES
expected=$(( $(stat -c %s "$out/poses.bin") / 96 - 540 ))
encoders=()
trap 'for pid in "${encoders[@]}"; do kill "$pid" 2>/dev/null || true; done' EXIT
for ((i=0; i*5400<expected; i++)); do
    port=$((NOVR_REPLAY_PORT+i))
    echo "file '$i.mp4'" >> "$out/parts.txt"
    if (( (i+1)*5400 < expected )); then echo 'duration 60' >> "$out/parts.txt"; fi
    ffmpeg -nostdin -loglevel warning -f rawvideo -pix_fmt rgba -s:v 2560x1440 -r 90 \
      -i "tcp://127.0.0.1:$port?listen=1&listen_timeout=2400000" \
      -vf 'scale=out_color_matrix=bt709:out_range=tv,format=yuv420p' \
      -colorspace bt709 -color_primaries bt709 -color_trc bt709 \
      -c:v hevc_nvenc -preset p5 -rc vbr -cq 17 -b:v 0 -bf 3 -tag:v hvc1 \
      -video_track_timescale 90000 -progress "$out/$i.progress" "$out/$i.mp4" &
    encoders+=("$!")
done
bash "$here/run-unity.sh" mission-replay
for pid in "${encoders[@]}"; do wait "$pid"; done
trap - EXIT
results=("$out"/novr-hud-unity.*/results)
ffmpeg -nostdin -loglevel warning -f concat -i "$out/parts.txt" -c copy -tag:v hvc1 -video_track_timescale 90000 "$out/video.mp4"
frames=$(ffprobe -v error -select_streams v:0 -show_entries stream=nb_frames -of csv=p=0 "$out/video.mp4")
[[ "$frames" == "$expected" ]] || { echo "Expected $expected frames, got $frames." >&2; exit 1; }
grep -q '48000 Stereo' "$results/replay.txt"
grep -q 'inside=True.*music=True' "$results/replay.txt"
audio="$results/sound.f32"
error=$(( $(stat -c %s "$audio") / 8 - frames * 48000 / 90 ))
(( error >= -2048 && error <= 2048 )) || { echo "Audio drift: $error samples." >&2; exit 1; }
samples=$(( frames * 48000 / 90 ))
fade=$(awk -v n="$samples" 'BEGIN {printf "%.6f",n/48000-.08}')
ffmpeg -nostdin -loglevel warning -i "$out/video.mp4" -f f32le -ar 48000 -ac 2 -i "$audio" \
  -map 0:v -map 1:a -c:v copy -af "afade=t=out:st=$fade:d=0.08,apad,atrim=end_sample=$samples" \
  -c:a aac -b:a 320k -movflags +faststart "$out/Q-4D-Inverno.mp4"
