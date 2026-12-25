======================================================================
  3D AI Disaster Sandbox — macOS 通用独立单机版使用说明
  (原生同时支持 Apple Silicon M1–M4 与 Intel Mac)
======================================================================

一、首次运行提示（重要 · 开源无公证 App 标准步骤）
  因为本项目为免费开源软件、未购买 Apple 付费公证证书，macOS 首次打开
  下载的 .app 时可能会提示“无法验证开发者”或“已损坏”。只需任选以下一种
  方式解除浏览器下载隔离属性即可永久正常打开：

  【方法 A（推荐，一行终端命令）】
    打开「终端 (Terminal)」，进入解压目录后运行：
      xattr -dr com.apple.quarantine DisasterSandbox.app
    随后双击 DisasterSandbox.app 即可正常运行！

  【方法 B（图形界面）】
    右键点击 DisasterSandbox.app ->「打开」-> 在系统设置「隐私与安全性」
    底部点击「仍要打开」。

二、接入本地免费大模型（Ollama / llama-server / LM Studio）
  1. 用文本编辑器打开 Launch_Local_LLM.command，按需修改模型名与地址。
  2. 双击 Launch_Local_LLM.command（或在终端运行 ./Launch_Local_LLM.command）
     即可将环境变量注入并启动 3D 沙盒。

三、接入云端大模型（Gemini / OpenAI / DeepSeek 等）
  1. 编辑 Launch_Cloud_API.command 填入你自己的 API Key。
  2. 运行 ./Launch_Cloud_API.command 启动并在游戏左侧切至云端轨道。

四、跨轮存档位置
  - 抗灾资料馆（DisasterArchiveLibrary.json）与幸存者老兵记忆
    （SurvivorLineage.json）自动保存在标准用户目录：
    ~/Library/Application Support/Godot/app_userdata/3D AI Disaster Sandbox/

官方网站：https://disaster-sandbox.pisa.world
开源仓库：https://github.com/voodooq/DisasterSandbox
======================================================================
