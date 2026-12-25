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
