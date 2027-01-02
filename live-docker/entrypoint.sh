#!/usr/bin/env bash
set -euo pipefail

RES="${STREAM_RES:-1280x720}"
FPS="${STREAM_FPS:-24}"
BITRATE="${STREAM_BITRATE:-2500k}"
GOP="$((FPS * 2))"
GODOT_BIN="${GODOT_BIN:-/app/DisasterSandbox.x86_64}"
RTMP_TARGET="${RTMP_URL:-DRY_RUN}"

# 稳健计算 FFmpeg bufsize（兼容 2500k / 2500K / 2.5M / 2.5m / 纯数字，异常写法回退 5000k）
compute_bufsize() {
  local raw="${1// /}"
  if [[ "$raw" =~ ^([0-9]+)([kK])$ ]]; then
    echo "$(( BASH_REMATCH[1] * 2 ))k"
  elif [[ "$raw" =~ ^([0-9]+(\.[0-9]+)?)([mM])$ ]]; then
    awk -v v="${BASH_REMATCH[1]}" 'BEGIN { printf "%dk\n", int(v * 2000 + 0.5) }'
  elif [[ "$raw" =~ ^[0-9]+$ ]]; then
    echo "$(( raw * 2 ))k"
  else
    echo "[WARN] 无法识别 STREAM_BITRATE=${raw}，回退 bufsize=5000k" >&2
    echo "5000k"
  fi
}

BUFSIZE="$(compute_bufsize "${BITRATE}")"

echo "[1/4] Starting Xvfb on ${DISPLAY} (${RES}x24)..."
Xvfb "${DISPLAY}" -screen 0 "${RES}x24" -ac +extension GLX +render -noreset &
XVFB_PID=$!
sleep 2

echo "[2/4] Cleaning stale PulseAudio locks & starting virtual sink..."
export PULSE_LATENCY_MSEC="${PULSE_LATENCY_MSEC:-250}"
rm -rf /tmp/pulse-* "${HOME}/.config/pulse/"*-runtime 2>/dev/null || true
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

cleanup() {
  echo "[EXIT] Stopping FFmpeg, Godot, Xvfb..."
  kill "${FFMPEG_PID:-}" "${GODOT_PID:-}" "${XVFB_PID:-}" 2>/dev/null || true
}
trap cleanup SIGTERM SIGINT

# 轮询 /health 最多 30s（每 2s 一次），提前就绪立刻放行，超时打印告警继续
echo "[3.5/4] Waiting for P3 /health readiness (up to 30s)..."
HEALTH_READY=0
for i in $(seq 1 15); do
  if ! kill -0 "${GODOT_PID}" 2>/dev/null; then
    echo "[FATAL] Godot exited during startup!"
    exit 1
  fi
  if curl -sf http://127.0.0.1:18765/health >/dev/null 2>&1; then
    HEALTH_READY=1
    echo "[OK] Godot /health ready in $((i * 2))s."
    break
  fi
  sleep 2
done
if [ "${HEALTH_READY}" -ne 1 ]; then
  echo "[WARN] /health not ready after 30s, continuing startup..."
fi

if [ -z "${RTMP_TARGET}" ] || [ "${RTMP_TARGET}" = "DRY_RUN" ]; then
  echo "[INFO] DRY_RUN mode: skipping FFmpeg RTMP push"
  while kill -0 "${GODOT_PID}" 2>/dev/null; do
    sleep 3
  done
  echo "[FATAL] Godot exited unexpectedly!"
  exit 1
fi

echo "[4/4] Starting FFmpeg RTMP push loop (bitrate=${BITRATE}, bufsize=${BUFSIZE})..."
while kill -0 "${GODOT_PID}" 2>/dev/null; do
  ffmpeg -hide_banner -loglevel warning \
    -thread_queue_size 32 -f x11grab -framerate "${FPS}" -video_size "${RES}" -i "${DISPLAY}.0" \
    -thread_queue_size 2048 -f pulse -i virtual_speaker.monitor \
    -c:v libx264 -preset "${FFMPEG_PRESET:-superfast}" -tune zerolatency \
    -threads "${FFMPEG_THREADS:-2}" -vsync cfr -r "${FPS}" \
    -b:v "${BITRATE}" -maxrate "${BITRATE}" -bufsize "${BUFSIZE}" \
    -pix_fmt yuv420p -g "${GOP}" \
    -af aresample=async=1:min_hard_comp=0.100000:first_pts=0 \
    -c:a aac -b:a 128k -ar 44100 -ac 2 \
    -f flv "${RTMP_TARGET}" &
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
