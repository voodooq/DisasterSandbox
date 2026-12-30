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

rem 灾难与直播参数（默认 mixed 混合随机；按需改为 natural / kaiju / other，或填 DISASTER_TYPE 锁定单灾种）
set "POPULATION_COUNT=24"
set "SABOTEUR_MODE=off"
set "SABOTEUR_REVEAL=0"
set "DISASTER_INTENSITY=high"
set "DISASTER_CATEGORY=mixed"
set "DISASTER_TYPE="
set "AUTO_NEXT_ROUND=1"
set "WINDOW_FULLSCREEN=1"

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
