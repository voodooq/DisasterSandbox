#!/usr/bin/env bash
set -euo pipefail

# 开播与容器健康检查脚本：
# - 始终校验 Godot 进程存活与免鉴权 P3 健康探针 GET /health（防 /panel 404 或 Token 401 误杀重启）；
# - 当 RTMP_URL 为空或 DRY_RUN 时跳过 FFmpeg 进程检查，便于离线抓图/录屏验收。
pgrep -f DisasterSandbox >/dev/null || { echo "[FAIL] Godot 进程未运行"; exit 1; }

RTMP_TARGET="${RTMP_URL:-DRY_RUN}"
if [ -n "${RTMP_TARGET}" ] && [ "${RTMP_TARGET}" != "DRY_RUN" ]; then
  pgrep -x ffmpeg >/dev/null || { echo "[FAIL] FFmpeg 推流进程未运行"; exit 1; }
fi

curl -sf http://127.0.0.1:18765/health >/dev/null || { echo "[FAIL] P3 互动网关 18765 /health 未响应"; exit 1; }

glx_out="$(glxinfo 2>/dev/null | grep -i 'OpenGL renderer' || true)"
if [ -n "${glx_out}" ]; then
  echo "[OK] ${glx_out}"
fi
MODE="live"
if [ -z "${RTMP_TARGET}" ] || [ "${RTMP_TARGET}" = "DRY_RUN" ]; then
  MODE="dry_run"
fi
echo "[OK] DisasterSandbox live healthcheck passed (mode=${MODE})."
