#!/usr/bin/env bash
set -euo pipefail

RES="${STREAM_RES:-1280x720}"
FPS="${STREAM_FPS:-24}"
BITRATE="${STREAM_BITRATE:-2500k}"
GOP="$((FPS * 2))"
GODOT_BIN="${GODOT_BIN:-/app/DisasterSandbox.x86_64}"

if [ -z "${RTMP_URL:-}" ]; then
  echo "[ERROR] 必须配置 RTMP_URL 环境变量"
  exit 1
fi

echo "[1/4] Starting Xvfb on ${DISPLAY} (${RES}x24)..."
Xvfb "${DISPLAY}" -screen 0 "${RES}x24" -ac +extension GLX +render -noreset &
XVFB_PID=$!
sleep 2

echo "[2/4] Starting PulseAudio virtual sink..."
pulseaudio --start --exit-idle-time=-1 --log-target=stderr
pactl load-module module-null-sink sink_name=virtual_speaker sink_properties=device.description=VirtualSpeaker >/dev/null
pactl set-default-sink virtual_speaker

echo "[3/4] Starting Godot Sandbox (Pure CPU opengl3 — 严禁传入 --headless)..."
"${GODOT_BIN}" \
  --display-driver x11 \
  --rendering-driver opengl3 \
  --resolution "${RES}" \
  --position 0,0 \
  --cloud-cpu-lite \
  ${GODOT_EXTRA_ARGS:-} &
GODOT_PID=$!
sleep 6

cleanup() {
  echo "[EXIT] Stopping FFmpeg, Godot, Xvfb..."
  kill "${FFMPEG_PID:-}" "${GODOT_PID:-}" "${XVFB_PID:-}" 2>/dev/null || true
}
trap cleanup SIGTERM SIGINT

echo "[4/4] Starting FFmpeg RTMP push loop..."
while kill -0 "${GODOT_PID}" 2>/dev/null; do
  ffmpeg -hide_banner -loglevel warning \
    -thread_queue_size 512 -f x11grab -framerate "${FPS}" -video_size "${RES}" -i "${DISPLAY}.0" \
    -thread_queue_size 512 -f pulse -i virtual_speaker.monitor \
    -c:v libx264 -preset "${FFMPEG_PRESET:-superfast}" -tune zerolatency \
    -threads "${FFMPEG_THREADS:-2}" -fps_mode cfr -r "${FPS}" \
    -b:v "${BITRATE}" -maxrate "${BITRATE}" -bufsize "$(( ${BITRATE%k} * 2 ))k" \
    -pix_fmt yuv420p -g "${GOP}" \
    -c:a aac -b:a 128k -ar 44100 -ac 2 \
    -f flv "${RTMP_URL}" &
  FFMPEG_PID=$!

  while kill -0 "${FFMPEG_PID}" 2>/dev/null; do
    if ! kill -0 "${GODOT_PID}" 2>/dev/null; then
      echo "[FATAL] Godot exited unexpectedly!"
      kill "${FFMPEG_PID}" 2>/dev/null || true
      exit 1
    fi
    sleep 3
  done

  echo "[WARN] FFmpeg disconnected, reconnecting in 3s..."
  sleep 3
done

exit 1
