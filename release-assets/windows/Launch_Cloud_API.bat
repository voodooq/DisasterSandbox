@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ========================================================
echo   3D AI Disaster Sandbox - Cloud API Launcher (Windows)
echo ========================================================
rem 请将下方引号内替换为你自己的 Gemini API Key（或改用 NVIDIA NIM / OpenAI 兼容多 Key 轮询）
set "GEMINI_API_KEY="
rem set "LLM_CLOUD_API_KEYS=key1,key2"
rem set "LLM_CLOUD_BASE_URL=https://integrate.api.nvidia.com/v1"
rem set "LLM_CLOUD_MODEL=nvidia/nemotron-3.5-super-vl-120b-a12b"
rem set "LLM_CLOUD_MODELS=nvidia/nemotron-3.5-super-vl-120b-a12b,meta/llama-3.3-70b-instruct"
set "LLM_LIVE_THOUGHT_INTERVAL_SEC=5.0"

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

if "%GEMINI_API_KEY%"=="" if "%LLM_CLOUD_API_KEY%"=="" if "%LLM_CLOUD_API_KEYS%"=="" (
  echo [Notice] No API key configured in Launch_Cloud_API.bat yet.
  echo          Right-click this file -^> Edit, set GEMINI_API_KEY or LLM_CLOUD_API_KEYS, then save.
  echo          Launching sandbox in default mode anyway...
)

if not exist "%~dp0DisasterSandbox.exe" (
  echo [ERROR] DisasterSandbox.exe not found!
  pause
  exit /b 1
)
start "" /D "%~dp0" "%~dp0DisasterSandbox.exe"
exit /b 0
