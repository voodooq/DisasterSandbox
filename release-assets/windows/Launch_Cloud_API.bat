@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ========================================================
echo   3D AI Disaster Sandbox - Cloud API Launcher (Windows)
echo ========================================================
rem 请将下方引号内替换为你自己的 Gemini API Key（或改用 LLM_CLOUD_API_KEY + LLM_CLOUD_BASE_URL + LLM_CLOUD_MODEL）
set "GEMINI_API_KEY="
rem set "LLM_CLOUD_API_KEY="
rem set "LLM_CLOUD_BASE_URL=https://api.openai.com/v1"
rem set "LLM_CLOUD_MODEL=gpt-4o-mini"

if "%GEMINI_API_KEY%"=="" if "%LLM_CLOUD_API_KEY%"=="" (
  echo [Notice] No API key configured in Launch_Cloud_API.bat yet.
  echo          Right-click this file -^> Edit, set GEMINI_API_KEY or LLM_CLOUD_API_KEY, then save.
  echo          Launching sandbox in default mode anyway...
)

if not exist "%~dp0DisasterSandbox.exe" (
  echo [ERROR] DisasterSandbox.exe not found!
  pause
  exit /b 1
)
start "" /D "%~dp0" "%~dp0DisasterSandbox.exe"
exit /b 0
