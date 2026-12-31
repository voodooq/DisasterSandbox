#!/usr/bin/env bash
set -euo pipefail

# 开播与容器健康检查脚本：校验渲染进程、FFmpeg 推流与 P3 免鉴权健康探针 /health（避免 /panel 缺 HTML 返回 404 或 Token 401 误杀重启）
pgrep -f DisasterSandbox >/dev/null || { echo "[FAIL] Godot 进程未运行"; exit 1; }
pgrep -x ffmpeg >/dev/null || { echo "[FAIL] FFmpeg 推流进程未运行"; exit 1; }
curl -sf http://127.0.0.1:18765/health >/dev/null || { echo "[FAIL] P3 互动网关 18765 /health 未响应"; exit 1; }
glx_out="$(glxinfo 2>/dev/null | grep -i 'OpenGL renderer' || true)"
if [ -n "${glx_out}" ]; then
  echo "[OK] ${glx_out}"
fi
echo "[OK] DisasterSandbox live healthcheck passed."
