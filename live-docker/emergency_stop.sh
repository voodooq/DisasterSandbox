#!/usr/bin/env bash
# DisasterSandbox 一键停播留证脚本（先采集日志/状态再优雅停容器 + 脱敏归档，严禁包含 .env / API Key / RTMP 推流码）
# 用法: ./emergency_stop.sh [-y|--yes] [停播原因]
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ENV_FILE="${ENV_FILE:-${SCRIPT_DIR}/.env}"
if [[ -f "$ENV_FILE" ]]; then
  set -a
  while IFS='=' read -r k v; do
    [[ -z "$k" || "$k" =~ ^[[:space:]]*# ]] && continue
    case "$k" in
      OPS_WEBHOOK_URL|TELEMETRY_DIR|CONTAINER_NAME)
        export "$k=$v"
        ;;
    esac
  done < "$ENV_FILE"
  set +a
fi

CONTAINER_NAME="${CONTAINER_NAME:-disaster-sandbox-live}"
TELEMETRY_HOST_DIR="${TELEMETRY_HOST_DIR:-${SCRIPT_DIR}/data/telemetry}"

AUTO_YES=0
REASON=""
while (( $# > 0 )); do
  case "$1" in
    -y|--yes)
      AUTO_YES=1
      shift
      ;;
    *)
      if [[ -z "$REASON" ]]; then
        REASON="$1"
      else
        REASON="${REASON} $1"
      fi
      shift
      ;;
  esac
done
REASON="${REASON:-manual_emergency_stop}"

if (( AUTO_YES == 0 )); then
  read -r -p "确认立即停止直播容器 ${CONTAINER_NAME} 并生成脱敏取证包? [y/N] " ans
  if [[ "$ans" != "y" && "$ans" != "Y" ]]; then
    echo "[CANCELLED] 已取消操作。"
    exit 0
  fi
fi

TS="$(date -u +%Y%m%d_%H%M%S)"
STAGE_DIR="$(mktemp -d)"
trap 'rm -rf "$STAGE_DIR"' EXIT
mkdir -p "$TELEMETRY_HOST_DIR"

printf 'ts=%sZ\ncontainer=%s\nreason=%s\n' "$TS" "$CONTAINER_NAME" "$REASON" > "${STAGE_DIR}/incident_reason.txt"

if command -v docker >/dev/null 2>&1; then
  # 严格先采证（logs + inspect .State），再优雅停容器，杜绝停/删容器导致 stdout 日志丢失！
  echo "[1/3] 先行导出脱敏容器状态与最近 500 行日志: ${CONTAINER_NAME}"
  docker logs --tail 500 "$CONTAINER_NAME" > "${STAGE_DIR}/container_tail.log" 2>&1 || true
  # 仅保留非敏感运行时状态，严禁把 Env 数组（含 Key/RTMP）写入取证包
  docker inspect -f '{{json .State}}' "$CONTAINER_NAME" > "${STAGE_DIR}/container_state.json" 2>&1 || true

  echo "[2/3] 优雅停止容器: ${CONTAINER_NAME}"
  if [[ -f "${SCRIPT_DIR}/docker-compose.yml" ]]; then
    (cd "$SCRIPT_DIR" && docker compose stop -t 15) || true
  else
    docker stop -t 15 "$CONTAINER_NAME" || true
  fi
else
  echo "[INFO] docker CLI 不可用，跳过采证/停容器步骤，仅归档本地遥测文件"
fi

# 严格脱敏过滤可能误落日志的敏感前缀
if [[ -f "${STAGE_DIR}/container_tail.log" ]]; then
  sed -i -E 's/(nvapi-[A-Za-z0-9_-]+)/[REDACTED]/g; s/(sk-[A-Za-z0-9_-]{12,})/[REDACTED]/g; s|(rtmp://[^[:space:]"]+)|rtmp://[REDACTED]|g' "${STAGE_DIR}/container_tail.log" || true
fi

echo "[3/3] 打包最近遥测与高光文件（严格排除 .env）"
mkdir -p "${STAGE_DIR}/telemetry"
if [[ -d "$TELEMETRY_HOST_DIR" ]]; then
  cp "${TELEMETRY_HOST_DIR}/runs_summary.csv" "${STAGE_DIR}/telemetry/" 2>/dev/null || true
  for f in $(ls -1t "${TELEMETRY_HOST_DIR}"/run_*.jsonl 2>/dev/null | head -n 5 || true); do
    cp "$f" "${STAGE_DIR}/telemetry/" 2>/dev/null || true
  done
  for f in $(ls -1t "${TELEMETRY_HOST_DIR}"/highlights_*.json 2>/dev/null | head -n 5 || true); do
    cp "$f" "${STAGE_DIR}/telemetry/" 2>/dev/null || true
  done
fi

ARCHIVE_PATH="${TELEMETRY_HOST_DIR}/incident_${TS}.tar.gz"
tar -czf "$ARCHIVE_PATH" -C "$STAGE_DIR" .
SHA_HEX="$(sha256sum "$ARCHIVE_PATH" 2>/dev/null | awk '{print $1}' || echo "N/A")"
SIZE_BYTES="$(wc -c < "$ARCHIVE_PATH" | tr -d ' ')"

if [[ -n "${OPS_WEBHOOK_URL:-}" ]]; then
  safe_reason="${REASON//\"/\\\"}"
  curl -fsS -m 5 -X POST -H "Content-Type: application/json" \
    -d "{\"msg_type\":\"text\",\"content\":{\"text\":\"[DisasterSandbox] Emergency stop: ${safe_reason} (archive=${ARCHIVE_PATH}, sha256=${SHA_HEX})\"}}" \
    "$OPS_WEBHOOK_URL" >/dev/null 2>&1 || true
fi

echo "[DONE] 停播留证完成"
echo "  Reason:  ${REASON}"
echo "  Archive: ${ARCHIVE_PATH}"
echo "  Size:    ${SIZE_BYTES} bytes"
echo "  SHA-256: ${SHA_HEX}"
