#!/usr/bin/env bash
# DisasterSandbox 宿主机轻量告警看门狗（支持 cron 调用、--once 自测与 --dry-run 结构化评估）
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
      OPS_WEBHOOK_URL|TELEMETRY_DIR|CONTAINER_NAME|DISK_CHECK_PATH|DISK_WARN_PCT|DISK_MIN_FREE_GB|MEM_WARN_PCT|MEM_CRIT_PCT|CONTAINER_RESTART_WARN|LOG_LOOKBACK_MIN|LOG_ERR_WARN_COUNT|STALE_TELEMETRY_MIN)
        export "$k=$v"
        ;;
    esac
  done < "$ENV_FILE"
  set +a
fi

CONTAINER_NAME="${CONTAINER_NAME:-disaster-sandbox-live}"
HEALTH_URL="${HEALTH_URL:-http://127.0.0.1:18765/health}"
TELEMETRY_HOST_DIR="${TELEMETRY_HOST_DIR:-${SCRIPT_DIR}/data/telemetry}"
DISK_CHECK_PATH="${DISK_CHECK_PATH:-${SCRIPT_DIR}}"
DISK_WARN_PCT="${DISK_WARN_PCT:-85}"
DISK_MIN_FREE_GB="${DISK_MIN_FREE_GB:-2}"
MEM_WARN_PCT="${MEM_WARN_PCT:-75}"
MEM_CRIT_PCT="${MEM_CRIT_PCT:-88}"
CONTAINER_RESTART_WARN="${CONTAINER_RESTART_WARN:-0}"
LOG_LOOKBACK_MIN="${LOG_LOOKBACK_MIN:-5}"
LOG_ERR_WARN_COUNT="${LOG_ERR_WARN_COUNT:-1}"
STALE_TELEMETRY_MIN="${STALE_TELEMETRY_MIN:-20}"
RESTART_COOLDOWN_SEC="${RESTART_COOLDOWN_SEC:-300}"
STATE_FILE="${TELEMETRY_HOST_DIR}/.watchdog_last_alert"
ONCE_MODE=0
DRY_RUN_MODE=0

for arg in "$@"; do
  case "$arg" in
    --once) ONCE_MODE=1 ;;
    --dry-run) DRY_RUN_MODE=1; ONCE_MODE=1 ;;
    *) ;;
  esac
done

log() {
  printf '[%s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"
}

send_alert() {
  local msg="$1"
  if (( DRY_RUN_MODE == 1 )); then
    return 0
  fi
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
  local severity="PASS"
  local exit_code=0
  local metric_restarts="N/A"
  local metric_mem_pct="N/A"
  local metric_disk_free_gb="N/A"
  local metric_log_errs="N/A"

  mark_warn() {
    if [[ "$severity" == "PASS" ]]; then
      severity="WARN"
      exit_code=1
    fi
    issues+=("$1")
  }

  mark_crit() {
    severity="CRIT"
    exit_code=2
    issues+=("$1")
  }

  # 1. 容器状态与重启次数检查（支持 WATCHDOG_MOCK_RESTARTS 用于本地 dry-run 验收）
  if [[ -n "${WATCHDOG_MOCK_RESTARTS:-}" ]]; then
    metric_restarts="$WATCHDOG_MOCK_RESTARTS"
    if (( WATCHDOG_MOCK_RESTARTS > CONTAINER_RESTART_WARN )); then
      mark_warn "restarts=${WATCHDOG_MOCK_RESTARTS}>${CONTAINER_RESTART_WARN}"
    fi
  elif command -v docker >/dev/null 2>&1; then
    local cstate
    cstate="$(docker inspect -f '{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}|{{.RestartCount}}' "$CONTAINER_NAME" 2>/dev/null || echo "missing|missing|0")"
    local status="${cstate%%|*}"
    local rest="${cstate#*|}"
    local health="${rest%%|*}"
    local restarts="${rest#*|}"
    metric_restarts="$restarts"
    if [[ "$status" != "running" ]]; then
      mark_crit "container=${status}"
    elif [[ "$health" == "unhealthy" ]]; then
      mark_crit "health=unhealthy"
    fi
    if [[ "$restarts" =~ ^[0-9]+$ ]] && (( restarts > CONTAINER_RESTART_WARN )); then
      mark_warn "restarts=${restarts}>${CONTAINER_RESTART_WARN}"
    fi
  else
    log "[INFO] docker CLI not found; skipping container check"
  fi

  # 2. HTTP 健康探针（dry-run 且显式跳过探针时忽略）
  if [[ "${WATCHDOG_SKIP_HEALTH:-0}" != "1" ]] && command -v curl >/dev/null 2>&1; then
    if ! curl -fsS -m 4 "$HEALTH_URL" >/dev/null 2>&1; then
      mark_warn "health_probe_failed(${HEALTH_URL})"
    fi
  fi

  # 3. 宿主机磁盘水位检查（占比 + 可用空间 < DISK_MIN_FREE_GB）
  if [[ -n "${WATCHDOG_MOCK_DISK_FREE_GB:-}" ]]; then
    metric_disk_free_gb="${WATCHDOG_MOCK_DISK_FREE_GB}"
    if awk "BEGIN{exit !(${WATCHDOG_MOCK_DISK_FREE_GB} < ${DISK_MIN_FREE_GB})}"; then
      mark_warn "disk_free=${WATCHDOG_MOCK_DISK_FREE_GB}GB<${DISK_MIN_FREE_GB}GB"
    fi
  elif command -v df >/dev/null 2>&1; then
    local disk_line disk_pct disk_avail_kb disk_free_gb target_disk_path
    target_disk_path="$DISK_CHECK_PATH"
    [[ -e "$target_disk_path" ]] || target_disk_path="$SCRIPT_DIR"
    disk_line="$(df -Pk "$target_disk_path" | awk 'NR==2{print $4, $5}')"
    disk_avail_kb="$(awk '{print $1}' <<< "$disk_line")"
    disk_pct="$(awk '{gsub("%","",$2); print $2}' <<< "$disk_line")"
    if [[ -n "$disk_avail_kb" && "$disk_avail_kb" =~ ^[0-9]+$ ]]; then
      disk_free_gb="$(awk "BEGIN{printf \"%.2f\", ${disk_avail_kb}/1048576}")"
      metric_disk_free_gb="$disk_free_gb"
      if awk "BEGIN{exit !(${disk_free_gb} < ${DISK_MIN_FREE_GB})}"; then
        mark_warn "disk_free=${disk_free_gb}GB<${DISK_MIN_FREE_GB}GB"
      fi
    fi
    if [[ -n "$disk_pct" && "$disk_pct" =~ ^[0-9]+$ ]] && (( disk_pct >= DISK_WARN_PCT )); then
      mark_warn "disk_pct=${disk_pct}%>=${DISK_WARN_PCT}%"
    fi
  fi

  # 4. 内存水位检查（优先容器 4核8G 指标，其次宿主机 /proc/meminfo）
  if [[ -n "${WATCHDOG_MOCK_MEM_PCT:-}" ]]; then
    metric_mem_pct="$WATCHDOG_MOCK_MEM_PCT"
    if (( WATCHDOG_MOCK_MEM_PCT >= MEM_CRIT_PCT )); then
      mark_crit "mem=${WATCHDOG_MOCK_MEM_PCT}%>=${MEM_CRIT_PCT}%"
    elif (( WATCHDOG_MOCK_MEM_PCT >= MEM_WARN_PCT )); then
      mark_warn "mem=${WATCHDOG_MOCK_MEM_PCT}%>=${MEM_WARN_PCT}%"
    fi
  elif [[ -r /proc/meminfo ]]; then
    local mem_pct
    mem_pct="$(awk '/MemTotal/{t=$2} /MemAvailable/{a=$2} END{if(t>0) printf "%d", (t-a)*100/t; else print 0}' /proc/meminfo)"
    metric_mem_pct="$mem_pct"
    if (( mem_pct >= MEM_CRIT_PCT )); then
      mark_crit "mem=${mem_pct}%>=${MEM_CRIT_PCT}%"
    elif (( mem_pct >= MEM_WARN_PCT )); then
      mark_warn "mem=${mem_pct}%>=${MEM_WARN_PCT}%"
    fi
  fi

  # 5. 近期日志 OOM / 推流断流关键词检查
  if [[ -n "${WATCHDOG_MOCK_LOG_ERRORS:-}" ]]; then
    metric_log_errs="$WATCHDOG_MOCK_LOG_ERRORS"
    if (( WATCHDOG_MOCK_LOG_ERRORS >= LOG_ERR_WARN_COUNT )); then
      mark_warn "log_errors=${WATCHDOG_MOCK_LOG_ERRORS}>=${LOG_ERR_WARN_COUNT}"
    fi
  elif command -v docker >/dev/null 2>&1; then
    local err_hits
    err_hits="$(docker logs --since "${LOG_LOOKBACK_MIN}m" "$CONTAINER_NAME" 2>&1 | grep -Eic 'OutOfMemory|OOM|killed process|Broken pipe|Connection reset|ffmpeg.*exited|failed to write trailer|RTMP.*error' || true)"
    metric_log_errs="${err_hits:-0}"
    if [[ "$metric_log_errs" =~ ^[0-9]+$ ]] && (( metric_log_errs >= LOG_ERR_WARN_COUNT )); then
      mark_warn "log_errors=${metric_log_errs}>=${LOG_ERR_WARN_COUNT}"
    fi
  fi

  # 6. 遥测目录陈旧检查
  if [[ -d "$TELEMETRY_HOST_DIR" ]]; then
    local latest_epoch
    latest_epoch="$(find "$TELEMETRY_HOST_DIR" -maxdepth 1 -name 'run_*.jsonl' -printf '%T@\n' 2>/dev/null | sort -nr | head -n 1 | cut -d. -f1 || true)"
    if [[ -n "$latest_epoch" ]]; then
      local age_min=$(( ( $(date +%s) - latest_epoch ) / 60 ))
      if (( age_min >= STALE_TELEMETRY_MIN )); then
        mark_warn "telemetry_stale=${age_min}m"
      fi
    fi
  fi

  local issue_str="none"
  if (( ${#issues[@]} > 0 )); then
    issue_str="${issues[*]}"
  fi

  if (( DRY_RUN_MODE == 1 )); then
    printf '{"mode":"dry-run","result":"%s","exit_code":%d,"metrics":{"restarts":"%s","mem_pct":"%s","disk_free_gb":"%s","log_errors":"%s"},"thresholds":{"restart_warn":%d,"mem_warn_pct":%d,"mem_crit_pct":%d,"disk_min_free_gb":%s,"log_err_warn_count":%d},"issues":"%s"}\n' \
      "$severity" "$exit_code" "$metric_restarts" "$metric_mem_pct" "$metric_disk_free_gb" "$metric_log_errs" \
      "$CONTAINER_RESTART_WARN" "$MEM_WARN_PCT" "$MEM_CRIT_PCT" "$DISK_MIN_FREE_GB" "$LOG_ERR_WARN_COUNT" \
      "${issue_str//\"/\\\"}"
    return "$exit_code"
  fi

  if (( exit_code > 0 )); then
    send_alert "Abnormal(${severity}): ${issue_str}"
    return "$exit_code"
  fi
  log "[OK] Watchdog check healthy"
  return 0
}

if (( DRY_RUN_MODE == 1 )); then
  check_once
  exit $?
fi

if (( ONCE_MODE == 1 )); then
  check_once || true
  exit 0
fi

while true; do
  check_once || true
  sleep 60
done
