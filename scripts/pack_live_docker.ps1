<#
.SYNOPSIS
    将 live-docker/ 校验并打包为 4核8G 纯 CPU Linux 云端部署包 live-docker-deploy.tar.gz。
.DESCRIPTION
    严格排除 .env、data/telemetry/* 与 data/saves/*，杜绝把本地密钥或测试日志打进部署包。
    需先将 Godot 4.8 (.NET) 导出的 Linux/X11 包放入 live-docker/app/DisasterSandbox.x86_64。
#>
[CmdletBinding()]
param(
    [string]$OutputPath = "e:\work\sanbox\DisasterSandbox_Release\live-docker-deploy.tar.gz"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$liveDockerDir = Join-Path $repoRoot "live-docker"
$appDir = Join-Path $liveDockerDir "app"
$audioDir = Join-Path $liveDockerDir "data\audio"
$modelsDir = Join-Path $liveDockerDir "data\models"

Write-Host "=== [1/4] 前置完整性校验 ===" -ForegroundColor Cyan

$missing = New-Object System.Collections.Generic.List[string]

$godotBin = Join-Path $appDir "DisasterSandbox.x86_64"
if (-not (Test-Path $godotBin)) {
    $missing.Add("缺少 Linux 可执行包: $godotBin（请先在 Godot 4.8 .NET 编辑器新增 Linux 预设并导出到此路径）")
}

$overrideCfg = Join-Path $appDir "override.cfg"
if (-not (Test-Path $overrideCfg)) {
    $missing.Add("缺少纯 CPU 渲染覆盖配置: $overrideCfg")
}

$requiredAudioFiles = @(
    "alarm.ogg",
    "ambient_city.ogg",
    "ambient_coast.ogg",
    "ambient_disaster.ogg",
    "ambient_indoor.ogg",
    "ambient_mountain.ogg",
    "bgm_calamity_loop.ogg",
    "bgm_calm_loop.ogg",
    "bgm_tension_loop.ogg",
    "clue_cleared.ogg",
    "defeat_sting.ogg",
    "heli_takeoff.ogg",
    "kaiju_roar.ogg",
    "onset_impact.ogg",
    "veh_car_loop.ogg",
    "veh_emergency_loop.ogg",
    "veh_suv_loop.ogg",
    "veh_van_loop.ogg",
    "victory_cheer.ogg"
)
foreach ($af in $requiredAudioFiles) {
    $afPath = Join-Path $audioDir $af
    if (-not (Test-Path $afPath)) {
        $missing.Add("缺少必需 CC0 音频: $afPath")
    }
}

$requiredOpsScripts = @(
    "entrypoint.sh",
    "healthcheck.sh",
    "verify_cloud.sh",
    "update_release.sh",
    "ops_watchdog.sh",
    "emergency_stop.sh",
    "telemetry_report.py"
)
foreach ($opsFile in $requiredOpsScripts) {
    $opsPath = Join-Path $liveDockerDir $opsFile
    if (-not (Test-Path $opsPath)) {
        $missing.Add("缺少必需运维脚本: $opsPath")
    }
}

$rosterJson = Join-Path $modelsDir "kaiju_roster.json"
$atlasPng = Join-Path $modelsDir "Atlas_Monsters.png"
if (-not (Test-Path $rosterJson) -or -not (Test-Path $atlasPng)) {
    $missing.Add("live-docker/data/models/ 缺少 kaiju_roster.json 或 Atlas_Monsters.png")
}

if ($missing.Count -gt 0) {
    Write-Host "[BLOCKED] 打包前校验未通过：" -ForegroundColor Red
    foreach ($item in $missing) {
        Write-Host "  - $item" -ForegroundColor Yellow
    }
    exit 1
}

# 强制确保 /app:ro 下的嵌套挂载占位目录存在（避免 Docker 在只读根卷挂载子目录时报错）
foreach ($placeholder in @(
    (Join-Path $appDir "Assets\Audio"),
    (Join-Path $appDir "Assets\Models\Kaiju")
)) {
    if (-not (Test-Path $placeholder)) {
        New-Item -ItemType Directory -Force -Path $placeholder | Out-Null
        Write-Host "[INFO] 已创建空挂载占位目录: $placeholder" -ForegroundColor Yellow
    }
}

# 强制校验 Linux 脚本为 LF 行尾
foreach ($shName in @("entrypoint.sh", "healthcheck.sh", "verify_cloud.sh", "update_release.sh", "ops_watchdog.sh", "emergency_stop.sh")) {
    $shPath = Join-Path $liveDockerDir $shName
    if (Test-Path $shPath) {
        $raw = [System.IO.File]::ReadAllText($shPath)
        if ($raw.Contains("`r")) {
            Write-Host "[INFO] 检测到 $shName 含 CR，自动转为 LF..." -ForegroundColor Yellow
            $lf = $raw.Replace("`r`n", "`n").Replace("`r", "`n")
            [System.IO.File]::WriteAllText($shPath, $lf, (New-Object System.Text.UTF8Encoding($false)))
        }
    }
}

Write-Host "=== [2/4] 使用 tar.exe 打包（严格排除 .env / telemetry / saves） ===" -ForegroundColor Cyan
$outDir = Split-Path -Parent $OutputPath
if (-not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}
if (Test-Path $OutputPath) {
    Remove-Item -Force $OutputPath
}

$tarCmd = Get-Command tar.exe -ErrorAction SilentlyContinue
if (-not $tarCmd) {
    throw "未找到 Windows 内置 tar.exe"
}

& $tarCmd.Source `
    --exclude="live-docker/.env" `
    --exclude="live-docker/.env.local" `
    --exclude="live-docker/raw_audio" `
    --exclude="live-docker/nuget.config" `
    --exclude="live-docker/__pycache__" `
    --exclude="__pycache__" `
    --exclude="live-docker/data/telemetry/*" `
    --exclude="live-docker/data/saves/*" `
    -czf $OutputPath `
    -C $repoRoot `
    "live-docker"

if ($LASTEXITCODE -ne 0) {
    throw "tar.exe 打包失败，退出码: $LASTEXITCODE"
}

# Windows tar.exe 会丢失 Linux 可执行位，使用 Python tarfile 归一化 0755 权限（原地原子替换）
$pythonExe = $null
foreach ($candidate in @("python", "python3", "py")) {
    $cmdInfo = Get-Command $candidate -ErrorAction SilentlyContinue
    if (-not $cmdInfo) {
        continue
    }
    $probeArgs = if ($candidate -eq "py") { @("-3", "-c", "import tarfile") } else { @("-c", "import tarfile") }
    try {
        & $cmdInfo.Source @probeArgs 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
            $pythonExe = @{ Source = $cmdInfo.Source; IsPy = ($candidate -eq "py") }
            break
        }
    } catch {
        continue
    }
}

if (-not $pythonExe) {
    Remove-Item -Force $OutputPath -ErrorAction SilentlyContinue
    throw "未找到可用 Python（需支持 tarfile 模块）以归一化归档内 Unix 0755 可执行权限，请将真实 python 加入 PATH 后重试。"
}

Write-Host "[INFO] 归一化归档内 Unix 权限（DisasterSandbox.x86_64 与 live-docker/*.sh -> 0755）..." -ForegroundColor Cyan
$tmpNormalized = "$OutputPath.tmp"
$normScript = @'
import os
import sys
import tarfile

src_path, dst_path = sys.argv[1], sys.argv[2]
exec_count = 0

with tarfile.open(src_path, "r:gz") as src, tarfile.open(dst_path, "w:gz") as dst:
    for member in src.getmembers():
        name = member.name.replace("\\", "/")
        member.name = name
        if member.isdir():
            member.mode = (member.mode | 0o755) & 0o777
        elif member.isfile() and (
            name == "live-docker/app/DisasterSandbox.x86_64"
            or (name.startswith("live-docker/") and name.endswith(".sh"))
        ):
            member.mode = 0o755
            exec_count += 1
        elif member.isfile():
            member.mode = max(member.mode & 0o777, 0o644) if (member.mode & 0o777) else 0o644
        fileobj = src.extractfile(member) if member.isfile() else None
        try:
            dst.addfile(member, fileobj)
        finally:
            if fileobj is not None:
                fileobj.close()

os.replace(dst_path, src_path)
print(f"NORMALIZED_EXEC_COUNT={exec_count}")
'@
$normArgs = if ($pythonExe.IsPy) { @("-3", "-", $OutputPath, $tmpNormalized) } else { @("-", $OutputPath, $tmpNormalized) }
$normScript | & $pythonExe.Source @normArgs
if ($LASTEXITCODE -ne 0) {
    Remove-Item -Force $tmpNormalized -ErrorAction SilentlyContinue
    Remove-Item -Force $OutputPath -ErrorAction SilentlyContinue
    throw "Python tarfile 归一化权限失败，退出码: $LASTEXITCODE"
}

Write-Host "=== [3/4] 校验归档不含敏感文件 ===" -ForegroundColor Cyan
$badEntries = & $tarCmd.Source -tzf $OutputPath | Select-String -Pattern "^live-docker/\.env$|^live-docker/\.env\.(?!example$)|raw_audio|nuget\.config|__pycache__|^live-docker/data/telemetry/.+|^live-docker/data/saves/.+"
if ($badEntries) {
    Remove-Item -Force $OutputPath
    throw "安全拦截：归档中检测到敏感/测试文件: $($badEntries -join ', ')"
}

Write-Host "=== [4/4] 打包完成 ===" -ForegroundColor Green
$pkg = Get-Item $OutputPath
$sizeMb = [Math]::Round($pkg.Length / 1MB, 2)
Write-Host ("归档路径: {0}" -f $pkg.FullName)
Write-Host ("归档大小: {0} MB ({1} bytes)" -f $sizeMb, $pkg.Length)
Write-Host ""
Write-Host "上云上传与解压命令示例：" -ForegroundColor Cyan
Write-Host ("  scp `"{0}`" user@YOUR_CLOUD_IP:~/" -f $pkg.FullName)
Write-Host "  ssh user@YOUR_CLOUD_IP 'tar -xzf ~/live-docker-deploy.tar.gz && cd ~/live-docker && cp -n .env.example .env && chmod +x entrypoint.sh healthcheck.sh verify_cloud.sh app/DisasterSandbox.x86_64'"
Write-Host "  # 编辑 ~/live-docker/.env 填入真实 RTMP_URL 与 API Key 后执行: ./verify_cloud.sh"
