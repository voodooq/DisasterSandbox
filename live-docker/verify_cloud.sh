#!/usr/bin/env bash
set -euo pipefail

# 4核8G 纯 CPU 云主机开播前一键验收脚本（严格 LF 换行符）
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "${SCRIPT_DIR}"

CONTAINER_NAME="disaster-sandbox-live"
TELEMETRY_HOST_DIR="${SCRIPT_DIR}/data/telemetry"
mkdir -p "${TELEMETRY_HOST_DIR}" "${SCRIPT_DIR}/data/saves" "${SCRIPT_DIR}/app/Assets/Audio" "${SCRIPT_DIR}/app/Assets/Models/Kaiju"
chmod -R a+rwX "${TELEMETRY_HOST_DIR}" "${SCRIPT_DIR}/data/saves" || true

echo "=== [1/5] 检查 BBR 与 Docker 环境 ==="
if command -v sysctl >/dev/null 2>&1; then
  CC="$(sysctl -n net.ipv4.tcp_congestion_control 2>/dev/null || echo unknown)"
  QDISC="$(sysctl -n net.core.default_qdisc 2>/dev/null || echo unknown)"
  echo "[INFO] tcp_congestion_control=${CC}, default_qdisc=${QDISC}"
  if [ "${CC}" != "bbr" ]; then
    echo "[WARN] 建议开启 BBR 以降低 RTMP 推流抖动（sysctl net.ipv4.tcp_congestion_control=bbr）"
  fi
fi

command -v docker >/dev/null 2>&1 || { echo "[FAIL] 未安装 docker"; exit 1; }
docker compose version >/dev/null 2>&1 || { echo "[FAIL] docker compose 插件不可用"; exit 1; }
if [ ! -f "./app/DisasterSandbox.x86_64" ]; then
  echo "[FAIL] 缺少 ./app/DisasterSandbox.x86_64"
  exit 1
fi
chmod +x ./app/DisasterSandbox.x86_64 ./entrypoint.sh ./healthcheck.sh ./verify_cloud.sh || true

echo "=== [2/5] 检查 .env 配置 ==="
if [ ! -f ".env" ]; then
  echo "[FAIL] 未找到 .env！请先执行: cp .env.example .env 并填入真实 RTMP_URL 与 API Key"
  exit 1
fi

echo "=== [3/5] 启动容器 (docker compose up -d --build) ==="
docker compose up -d --build

echo "=== [4/5] 等待 /health 就绪并采样资源占用 ==="
HEALTH_OK=0
for i in $(seq 1 30); do
  if curl -sf http://127.0.0.1:18765/health >/dev/null 2>&1; then
    HEALTH_OK=1
    echo "[OK] 第 ${i} 次探测 /health 正常"
    curl -s http://127.0.0.1:18765/health
    echo ""
    break
  fi
  sleep 2
done

if [ "${HEALTH_OK}" -ne 1 ]; then
  echo "[FAIL] 60s 内 /health 未就绪，打印最近日志："
  docker compose logs --tail=60
  exit 1
fi

echo "--- 容器 CPU / 内存占用 ---"
docker stats --no-stream --format "table {{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}\t{{.MemPerc}}" "${CONTAINER_NAME}"

echo "--- 验证容器内 liveuser 对 /data/telemetry 与 /data/saves 可写 ---"
docker exec "${CONTAINER_NAME}" sh -c 'touch /data/telemetry/.wtest /data/saves/.wtest && rm -f /data/telemetry/.wtest /data/saves/.wtest'
echo "[OK] /data/telemetry 与 /data/saves 写入权限校验通过"

echo "=== [5/5] 抓取 :99.0 静帧 check.png 与 15s 带音轨 check.mp4 ==="
STREAM_RES_VAL="$(grep -E '^STREAM_RES=' .env | tail -n 1 | cut -d '=' -f2- | tr -d '[:space:]' || true)"
RES="${STREAM_RES_VAL:-1280x720}"

docker exec "${CONTAINER_NAME}" ffmpeg -y -hide_banner -loglevel warning \
  -f x11grab -video_size "${RES}" -i :99.0 -frames:v 1 /data/telemetry/check.png

docker exec "${CONTAINER_NAME}" ffmpeg -y -hide_banner -loglevel warning \
  -thread_queue_size 512 -f x11grab -framerate 24 -video_size "${RES}" -i :99.0 \
  -thread_queue_size 512 -f pulse -i virtual_speaker.monitor \
  -t 15 -c:v libx264 -preset superfast -pix_fmt yuv420p \
  -c:a aac -b:a 128k -ar 44100 -ac 2 \
  /data/telemetry/check.mp4

echo "=== 验收完成 ==="
[ -s "${TELEMETRY_HOST_DIR}/check.png" ] || { echo "[FAIL] check.png 缺失或为空"; exit 1; }
[ -s "${TELEMETRY_HOST_DIR}/check.mp4" ] || { echo "[FAIL] check.mp4 缺失或为空"; exit 1; }
ls -lh "${TELEMETRY_HOST_DIR}/check.png" "${TELEMETRY_HOST_DIR}/check.mp4"
echo "可将上述两文件 scp 拉回本地目视检查画面、字幕、字体与背景音轨。"
