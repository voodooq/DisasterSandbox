#!/usr/bin/env bash
# DisasterSandbox 宿主机轻量告警看门狗（支持 cron 每 2 分钟调用或 --once 自测）
# 严禁硬编码任何真实 Webhook URL / API Key / RTMP 推流码，一律从 .env 或环境变量注入。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ENV_FILE="${ENV_FILE:-${SCRIPT_DIR}/.env}"
if [[ -f "$ENV_FILE" ]]; then
  set -a
  # 仅读取受控运维字段，避免污染 shell
  while IFS='=' read -r k v; do
    [[ -z "$k" || "$k" =~ ^[[:space:]]*# ]] && continue
    case "$k" in
      OPS_WEBHOOK_URL|TELEMETRY_DIR|CONTAINER_NAME|DISK_WARN_PCT|MEM_WARN_PCT|STALE_TELEMETRY_MIN)
        export "$k=$v"
        ;;
    esac
  done < "$ENV_FILE"
  set +a
fi

CONTAINER_NAME="${CONTAINER_NAME:-disaster-sandbox-live}"
HEALTH_URL="${HEALTH_URL:-http://127.0.0.1:18765/health}"
TELEMETRY_HOST_DIR="${TELEMETRY_HOST_DIR:-${SCRIPT_DIR}/data/telemetry}"
DISK_WARN_PCT="${DISK_WARN_PCT:-85}"
MEM_WARN_PCT="${MEM_WARN_PCT:-90}"
STALE_TELEMETRY_MIN="${STALE_TELEMETRY_MIN:-20}"
RESTART_COOLDOWN_SEC="${RESTART_COOLDOWN_SEC:-300}"
STATE_FILE="${TELEMETRY_HOST_DIR}/.watchdog_last_alert"
ONCE_MODE=0
if [[ "${1:-}" == "--once" ]]; then
  ONCE_MODE=1
fi

log() {
  printf '[%s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"
}

send_alert() {
  local msg="$1"
  local now_ts last_ts=0
  now_ts="$(date +%s)"
  if [[ -f "$STATE_FILE" ]]; then
    last_ts="$(cat "$STATE_FILE" 2>/dev/null || echo 0)"
  fi
  if (( now_ts - last_ts < RESTART_COOLDOWN_SEC )); then
    log "[SUPPRESSED] $msg"
    return 0
  fi
  mkdir -p "$TELEMETRY_HOST_DIR"
  echo "$now_ts" > "$STATE_FILE"
  log "[ALERT] $msg"
  if [[ -n "${OPS_WEBHOOK_URL:-}" ]]; then
    local escaped="${msg//\"/\\\"}"
    curl -fsS -m 5 -X POST -H "Content-Type: application/json" \
      -d "{\"msg_type\":\"text\",\"content\":{\"text\":\"[DisasterSandbox] ${escaped}\"}}" \
      "$OPS_WEBHOOK_URL" >/dev/null 2>&1 || log "[WARN] Webhook delivery failed"
  fi
}

check_once() {
  local issues=()

  # 1. 容器状态检查（宿主机无 docker 时仅记提醒不崩溃）
  if command -v docker >/dev/null 2>&1; then
    local cstate
    cstate="$(docker inspect -f '{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' "$CONTAINER_NAME" 2>/dev/null || echo "missing|missing")"
    local status="${cstate%%|*}"
    local health="${cstate##*|}"
    if [[ "$status" != "running" ]]; then
      issues+=("container=${status}")
    elif [[ "$health" == "unhealthy" ]]; then
      issues+=("health=unhealthy")
    fi
  else
    log "[INFO] docker CLI not found; skipping container check"
  fi

  # 2. HTTP 健康探针
  if command -v curl >/dev/null 2>&1; then
    if ! curl -fsS -m 4 "$HEALTH_URL" >/dev/null 2>&1; then
      issues+=("health_probe_failed(${HEALTH_URL})")
    fi
  fi

  # 3. 磁盘水位检查
  if command -v df >/dev/null 2>&1; then
    local disk_pct
    disk_pct="$(df -P "$SCRIPT_DIR" | awk 'NR==2{gsub("%","",$5); print $5}')"
    if [[ -n "$disk_pct" ]] && (( disk_pct >= DISK_WARN_PCT )); then
      issues+=("disk=${disk_pct}%>=${DISK_WARN_PCT}%")
    fi
  fi

  # 4. 内存水位检查（Linux /proc/meminfo）
  if [[ -r /proc/meminfo ]]; then
    local mem_pct
    mem_pct="$(awk '/MemTotal/{t=$2} /MemAvailable/{a=$2} END{if(t>0) printf "%d", (t-a)*100/t; else print 0}' /proc/meminfo)"
    if (( mem_pct >= MEM_WARN_PCT )); then
      issues+=("mem=${mem_pct}%>=${MEM_WARN_PCT}%")
    fi
  fi

  # 5. 遥测目录陈旧检查
  if [[ -d "$TELEMETRY_HOST_DIR" ]]; then
    local latest_epoch
    latest_epoch="$(find "$TELEMETRY_HOST_DIR" -maxdepth 1 -name 'run_*.jsonl' -printf '%T@\n' 2>/dev/null | sort -nr | head -n 1 | cut -d. -f1 || true)"
    if [[ -n "$latest_epoch" ]]; then
      local age_min=$(( ( $(date +%s) - latest_epoch ) / 60 ))
      if (( age_min >= STALE_TELEMETRY_MIN )); then
        issues+=("telemetry_stale=${age_min}m")
      fi
    fi
  fi

  if (( ${#issues[@]} > 0 )); then
    send_alert "Abnormal: ${issues[*]}"
    return 1
  fi
  log "[OK] Watchdog check healthy"
  return 0
}

if (( ONCE_MODE == 1 )); then
  check_once || true
  exit 0
fi

while true; do
  check_once || true
  sleep 60
done
