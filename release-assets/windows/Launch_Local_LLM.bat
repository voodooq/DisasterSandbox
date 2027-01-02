@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ========================================================
echo   3D AI Disaster Sandbox - Local LLM Launcher (Windows)
echo ========================================================
rem 默认对接本机 Ollama (http://127.0.0.1:11434/v1)，也可改为 llama-server / LM Studio / Strata 端口与模型名
if "%LLM_LOCAL_BASE_URL%"=="" set "LLM_LOCAL_BASE_URL=http://127.0.0.1:11434/v1"
if "%LLM_LOCAL_MODEL%"=="" set "LLM_LOCAL_MODEL=qwen2.5:7b"
if "%LLM_LOCAL_TIMEOUT_MS%"=="" set "LLM_LOCAL_TIMEOUT_MS=60000"
set "LLM_MAX_PARALLEL=1"
set "LLM_MIN_INTERVAL_SEC=0"

rem 内奸与人口配置（POPULATION_COUNT 支持 10~50；SABOTEUR_MODE: off/random/fixed2；SABOTEUR_REVEAL: 0/1）
set "POPULATION_COUNT=24"
set "SABOTEUR_MODE=off"
set "SABOTEUR_REVEAL=0"

rem 灾难配置（默认 mixed 混合随机；按需改为 natural / kaiju / other，或填 DISASTER_TYPE 锁定单灾种）
rem   烈度 DISASTER_INTENSITY: high(默认 Ⅲ~Ⅳ) / abyss(Ⅳ) / standard(Ⅱ~Ⅳ) / full(Ⅰ~Ⅳ)
rem   大类 DISASTER_CATEGORY:  mixed(默认) / natural / kaiju / other
rem   单灾 DISASTER_TYPE:      kaiju_duo / kaiju_titan / kaiju_ape / kaiju_dragon / kaiju_worm / kaiju_brood / tsunami / flood / blizzard / quake / volcano / tornado / meteor / solar_emp / heatwave / mudslide / storm / drought / acid / rift / chlorine / nanobot / spore / nuke / fire / plague / zombie / alien / war
set "DISASTER_INTENSITY=high"
set "DISASTER_CATEGORY=mixed"
set "DISASTER_TYPE="

rem 24h 自动连播与无边框真全屏（1/0）
set "AUTO_NEXT_ROUND=1"
set "WINDOW_FULLSCREEN=1"

rem POV 主角与火种传承（off / random / medic / engineer / hoarder / whistleblower / elder / youth）
set "POV_ARCHETYPE=off"

rem 灾前思考配额覆盖：0=自动平衡档(24人群像160/POV195, 50人群像220/POV260)，填60~400可手动覆盖
set "PRE_DISASTER_THOUGHT_BUDGET=0"

rem 可选：跨局火种存档目录 / L1 付费环境事件阀门（0=关闭默认）
rem set "TORCH_SAVE_DIR="
rem set "ENABLE_L1_PAID_EVENTS=0"

set "GEMINI_API_KEY="
set "LLM_CLOUD_API_KEY="

echo Endpoint : %LLM_LOCAL_BASE_URL%
echo Model    : %LLM_LOCAL_MODEL% (Timeout %LLM_LOCAL_TIMEOUT_MS%ms)
echo Probing local LLM endpoint...

set "HTTP_CODE=000"
for /f %%i in ('curl.exe --noproxy "*" -s -o nul -w "%%{http_code}" -m 15 -H "Content-Type: application/json" -d "{\"model\":\"%LLM_LOCAL_MODEL%\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"max_tokens\":1}" %LLM_LOCAL_BASE_URL%/chat/completions') do set "HTTP_CODE=%%i"
if "%HTTP_CODE%"=="200" goto SERVER_OK

echo.
echo [Info] Local LLM not detected (HTTP %HTTP_CODE%) at %LLM_LOCAL_BASE_URL%.
echo        You can start Ollama ("ollama pull %LLM_LOCAL_MODEL%") or switch to Offline Demo inside the app.
echo        Launching sandbox now...
goto LAUNCH_GAME

:SERVER_OK
echo [OK] Local LLM is ONLINE and READY (HTTP 200)!

:LAUNCH_GAME
if not exist "%~dp0DisasterSandbox.exe" goto NO_EXE
start "" /D "%~dp0" "%~dp0DisasterSandbox.exe"
exit /b 0

:NO_EXE
echo [ERROR] DisasterSandbox.exe not found in current folder!
pause
exit /b 1
