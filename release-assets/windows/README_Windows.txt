======================================================================
  3D AI Disaster Sandbox — Windows 64位 独立单机版使用说明
======================================================================

一、零配置直接启动（无需安装 Godot 或 .NET）
  1. 将整个压缩包完整解压到任意目录（请保持 DisasterSandbox.exe、
     DisasterSandbox.pck 与 data_Engine.Presentation_windows_x86_64
     位于同一文件夹内）。
  2. 直接双击 DisasterSandbox.exe 即可进入 3D 沙盒！
     - 无大模型时，在左侧「AI 决策大脑」切换为「离线演示(Mock)」即可体验。

二、接入本地免费大模型（推荐，0 API 费用）
  1. 安装并运行 Ollama（https://ollama.com）或 llama-server / LM Studio。
  2. 右键编辑 Launch_Local_LLM.bat，按实际修改 LLM_LOCAL_BASE_URL 与
     LLM_LOCAL_MODEL（默认 Ollama http://127.0.0.1:11434/v1）。
  3. 双击 Launch_Local_LLM.bat 启动游戏。

三、接入云端大模型（Gemini / OpenAI / DeepSeek 等）
  1. 右键编辑 Launch_Cloud_API.bat，填入你自己的 GEMINI_API_KEY 或
     LLM_CLOUD_API_KEY / LLM_CLOUD_BASE_URL / LLM_CLOUD_MODEL。
  2. 保存后双击 Launch_Cloud_API.bat 启动，在左侧切至云端轨道即可。

四、操作与存档说明
  - 全鼠标观察：左键按住拖拽平移、左键单击跟拍 NPC、右键拖拽旋转、滚轮缩放。
  - 跨轮老兵记忆（SurvivorLineage.json）与抗灾资料馆（DisasterArchiveLibrary.json）
    自动保存在本文件夹中，便携易备份。

官方网站：https://disaster-sandbox.pisa.world
开源仓库：https://github.com/voodooq/DisasterSandbox
======================================================================
