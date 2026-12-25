#!/bin/bash
set -e
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_PATH="$SCRIPT_DIR/DisasterSandbox.app"

echo "========================================================"
echo "  3D AI Disaster Sandbox - Cloud API Launcher (macOS)"
echo "========================================================"

# 请将下方引号内替换为你自己的 Gemini API Key（或配置 OpenAI 兼容端点）
export GEMINI_API_KEY="${GEMINI_API_KEY:-}"
# export LLM_CLOUD_API_KEY=""
# export LLM_CLOUD_BASE_URL="https://api.openai.com/v1"
# export LLM_CLOUD_MODEL="gpt-4o-mini"

if [ -z "$GEMINI_API_KEY" ] && [ -z "$LLM_CLOUD_API_KEY" ]; then
  echo "[Notice] No API key set in Launch_Cloud_API.command yet."
  echo "         Edit this file to set GEMINI_API_KEY or LLM_CLOUD_API_KEY."
  echo "         Launching sandbox in default mode anyway..."
fi

if [ ! -d "$APP_PATH" ]; then
  echo "[ERROR] DisasterSandbox.app not found next to this script!"
  exit 1
fi

xattr -dr com.apple.quarantine "$APP_PATH" 2>/dev/null || true
EXEC_NAME=$(/usr/libexec/PlistBuddy -c "Print :CFBundleExecutable" "$APP_PATH/Contents/Info.plist" 2>/dev/null || true)
if [ -n "$EXEC_NAME" ] && [ -x "$APP_PATH/Contents/MacOS/$EXEC_NAME" ]; then
  exec "$APP_PATH/Contents/MacOS/$EXEC_NAME"
fi
BIN_PATH=$(find "$APP_PATH/Contents/MacOS" -maxdepth 1 -type f -perm +111 | head -n 1)
if [ -n "$BIN_PATH" ]; then
  exec "$BIN_PATH"
fi
open "$APP_PATH"
