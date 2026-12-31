#!/usr/bin/env bash
set -euo pipefail

# 云端安全升级脚本：SHA-256 强制校验、保留 override.cfg、清理旧 DLL 与重复 Assets 并重建只读挂载占位目录
# 用法：./update_release.sh <tag> [github_mirror_prefix]
# 示例：./update_release.sh v1.4.0-rc4
#       ./update_release.sh v1.4.0-rc4 https://ghfast.top/

if [ "$#" -lt 1 ] || [ -z "${1:-}" ]; then
  echo "用法: $0 <tag> [github_mirror_prefix]" >&2
  echo "示例: $0 v1.4.0-rc4" >&2
  exit 1
fi

TAG="$1"
MIRROR_PREFIX="${2:-}"
REPO="voodooq/DisasterSandbox"
ZIP_NAME="DisasterSandbox-${TAG}-Linux-x64.zip"
BASE_URL="https://github.com/${REPO}/releases/download/${TAG}"
if [ -n "${MIRROR_PREFIX}" ]; then
  MIRROR_PREFIX="${MIRROR_PREFIX%/}/"
  ZIP_URL="${MIRROR_PREFIX}${BASE_URL}/${ZIP_NAME}"
  SUMS_URL="${MIRROR_PREFIX}${BASE_URL}/SHA256SUMS.txt"
else
  ZIP_URL="${BASE_URL}/${ZIP_NAME}"
  SUMS_URL="${BASE_URL}/SHA256SUMS.txt"
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APP_DIR="${SCRIPT_DIR}/app"
TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/ds_update_${TAG}_XXXXXX")"
OVERRIDE_BAK=""

cleanup() {
  rm -rf "${TMP_DIR}"
  if [ -n "${OVERRIDE_BAK}" ] && [ -f "${OVERRIDE_BAK}" ]; then
    rm -f "${OVERRIDE_BAK}"
  fi
}
trap cleanup EXIT

command -v curl >/dev/null 2>&1 || { echo "[FAIL] 缺少 curl"; exit 1; }
command -v unzip >/dev/null 2>&1 || { echo "[FAIL] 缺少 unzip"; exit 1; }
command -v sha256sum >/dev/null 2>&1 || { echo "[FAIL] 缺少 sha256sum"; exit 1; }

echo "=== [1/5] 下载 ${TAG} 的 SHA256SUMS.txt 与 Linux 包（支持断点续传） ==="
echo "[INFO] SUMS_URL=${SUMS_URL}"
echo "[INFO] ZIP_URL=${ZIP_URL}"
curl -fL --retry 5 --retry-delay 2 --connect-timeout 15 -o "${TMP_DIR}/SHA256SUMS.txt" "${SUMS_URL}"
curl -fL -C - --retry 5 --retry-delay 2 --connect-timeout 15 -o "${TMP_DIR}/${ZIP_NAME}" "${ZIP_URL}"

echo "=== [2/5] 强制执行 SHA-256 完整性校验 ==="
EXPECTED_LINE="$(grep -F "${ZIP_NAME}" "${TMP_DIR}/SHA256SUMS.txt" | head -n 1 || true)"
if [ -z "${EXPECTED_LINE}" ]; then
  echo "[FAIL] SHA256SUMS.txt 中未找到 ${ZIP_NAME} 条目，拒绝覆盖！" >&2
  exit 1
fi
EXPECTED_HASH="$(printf '%s' "${EXPECTED_LINE}" | awk '{print tolower($1)}')"
ACTUAL_HASH="$(sha256sum "${TMP_DIR}/${ZIP_NAME}" | awk '{print tolower($1)}')"
echo "[INFO] Expected: ${EXPECTED_HASH}"
echo "[INFO] Actual:   ${ACTUAL_HASH}"
if [ "${EXPECTED_HASH}" != "${ACTUAL_HASH}" ]; then
  echo "[FAIL] SHA-256 校验失败，已中止退出且未改动 ${APP_DIR}！" >&2
  exit 1
fi
echo "[OK] SHA-256 校验通过"

echo "=== [3/5] 解压新包并定位二进制根目录 ==="
EXTRACT_DIR="${TMP_DIR}/extracted"
mkdir -p "${EXTRACT_DIR}"
unzip -qo "${TMP_DIR}/${ZIP_NAME}" -d "${EXTRACT_DIR}"

BIN_PATH="$(find "${EXTRACT_DIR}" -type f -name "DisasterSandbox.x86_64" | head -n 1 || true)"
if [ -z "${BIN_PATH}" ]; then
  echo "[FAIL] 压缩包内未找到 DisasterSandbox.x86_64！" >&2
  exit 1
fi
SRC_ROOT="$(dirname "${BIN_PATH}")"
echo "[INFO] 检测到新包根目录: ${SRC_ROOT}"

echo "=== [4/5] 安全替换 ${APP_DIR}（保留 override.cfg 并清理旧 DLL） ==="
mkdir -p "${APP_DIR}"
if [ -f "${APP_DIR}/override.cfg" ]; then
  OVERRIDE_BAK="$(mktemp "${TMPDIR:-/tmp}/override_bak_XXXXXX.cfg")"
  cp -f "${APP_DIR}/override.cfg" "${OVERRIDE_BAK}"
fi

# 彻底清理旧二进制与托管目录，杜绝旧 DLL 残留
rm -rf "${APP_DIR}/DisasterSandbox.x86_64" \
       "${APP_DIR}/DisasterSandbox.pck" \
       "${APP_DIR}/data_Engine.Presentation_linuxbsd_x86_64" \
       "${APP_DIR}/Assets"

cp -f "${SRC_ROOT}/DisasterSandbox.x86_64" "${APP_DIR}/DisasterSandbox.x86_64"
cp -f "${SRC_ROOT}/DisasterSandbox.pck" "${APP_DIR}/DisasterSandbox.pck"
if [ -d "${SRC_ROOT}/data_Engine.Presentation_linuxbsd_x86_64" ]; then
  cp -rf "${SRC_ROOT}/data_Engine.Presentation_linuxbsd_x86_64" "${APP_DIR}/data_Engine.Presentation_linuxbsd_x86_64"
else
  echo "[FAIL] 新包缺少 data_Engine.Presentation_linuxbsd_x86_64 目录！" >&2
  exit 1
fi
for opt_file in LiveTestPanel.html LICENSE.txt; do
  if [ -f "${SRC_ROOT}/${opt_file}" ]; then
    cp -f "${SRC_ROOT}/${opt_file}" "${APP_DIR}/${opt_file}"
  fi
done

if [ -n "${OVERRIDE_BAK}" ] && [ -f "${OVERRIDE_BAK}" ]; then
  cp -f "${OVERRIDE_BAK}" "${APP_DIR}/override.cfg"
  echo "[OK] 已保留并恢复原有 app/override.cfg"
fi

# 清理可能自带的重复资产并重建空只读挂载占位目录
rm -rf "${APP_DIR}/Assets"
mkdir -p "${APP_DIR}/Assets/Audio" "${APP_DIR}/Assets/Models/Kaiju"
chmod +x "${APP_DIR}/DisasterSandbox.x86_64"

echo "=== [5/5] 核验 .NET 自包含运行时文件 ==="
CORECLR_SO="${APP_DIR}/data_Engine.Presentation_linuxbsd_x86_64/libcoreclr.so"
HOSTFXR_SO="${APP_DIR}/data_Engine.Presentation_linuxbsd_x86_64/libhostfxr.so"
if [ -f "${CORECLR_SO}" ]; then
  echo "[OK] libcoreclr.so 已存在 ($(stat -c%s "${CORECLR_SO}") bytes)"
else
  echo "[WARN] 未在 data_Engine.Presentation_linuxbsd_x86_64 中找到 libcoreclr.so"
fi
if [ -f "${HOSTFXR_SO}" ]; then
  echo "[OK] libhostfxr.so 已存在 ($(stat -c%s "${HOSTFXR_SO}") bytes)"
else
  echo "[WARN] 未在 data_Engine.Presentation_linuxbsd_x86_64 中找到 libhostfxr.so"
fi

echo "=== 升级完成：${TAG} 已安全就位 ==="
