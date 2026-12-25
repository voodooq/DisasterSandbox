#!/bin/bash
set -e
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_PATH="$SCRIPT_DIR/DisasterSandbox.app"

echo "========================================================"
echo "  3D AI Disaster Sandbox - Local LLM Launcher (macOS)"
echo "========================================================"

# 默认对接本机 Ollama (http://127.0.0.1:11434/v1)，也可改为 llama-server / LM Studio 地址与模型名
export LLM_LOCAL_BASE_URL="${LLM_LOCAL_BASE_URL:-http://127.0.0.1:11434/v1}"
export LLM_LOCAL_MODEL="${LLM_LOCAL_MODEL:-qwen2.5:7b}"
export LLM_LOCAL_TIMEOUT_MS="${LLM_LOCAL_TIMEOUT_MS:-60000}"
unset GEMINI_API_KEY
unset LLM_CLOUD_API_KEY

echo "Endpoint : $LLM_LOCAL_BASE_URL"
echo "Model    : $LLM_LOCAL_MODEL (Timeout ${LLM_LOCAL_TIMEOUT_MS}ms)"

HTTP_CODE=$(curl --noproxy "*" -s -o /dev/null -w "%{http_code}" -m 15 \
  -H "Content-Type: application/json" \
  -d "{\"model\":\"$LLM_LOCAL_MODEL\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"max_tokens\":1}" \
  "$LLM_LOCAL_BASE_URL/chat/completions" || true)

if [ "$HTTP_CODE" = "200" ]; then
  echo "[OK] Local LLM is ONLINE and READY (HTTP 200)!"
else
  echo "[Info] Local LLM not detected (HTTP ${HTTP_CODE:-000}). Launching sandbox anyway..."
  echo "       Start Ollama or switch to Offline Demo inside the app."
fi

if [ ! -d "$APP_PATH" ]; then
  echo "[ERROR] DisasterSandbox.app not found next to this script!"
  exit 1
fi

# 自动移除浏览器下载可能附加的隔离属性，确保首次启动顺畅
xattr -dr com.apple.quarantine "$APP_PATH" 2>/dev/null || true

# 动态读取 Info.plist 中的 CFBundleExecutable，确保直接启动真实二进制并透传环境变量
EXEC_NAME=$(/usr/libexec/PlistBuddy -c "Print :CFBundleExecutable" "$APP_PATH/Contents/Info.plist" 2>/dev/null || true)
if [ -n "$EXEC_NAME" ] && [ -x "$APP_PATH/Contents/MacOS/$EXEC_NAME" ]; then
  exec "$APP_PATH/Contents/MacOS/$EXEC_NAME"
fi
BIN_PATH=$(find "$APP_PATH/Contents/MacOS" -maxdepth 1 -type f -perm +111 | head -n 1)
if [ -n "$BIN_PATH" ]; then
  exec "$BIN_PATH"
fi
open "$APP_PATH"
