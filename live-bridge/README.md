# P4 直播平台弹幕桥接器模板

本目录提供与主力直播平台（B 站 / YouTube Live / 抖音）对接的最小白名单桥接模板：

- **绝对隔离**：`danmaku_bridge.py` 仅放行 `#蓝`、`#红`、`#查1~#6`、`7`、`8`、`9` 等白名单口令，任何自由文本、URL 或敏感词都在进入游戏网关前丢弃，**绝不污染 LLM Prompt**。
- **接入方式**：在你的平台监听脚本中调用 `forward_command_to_sandbox(viewer_id, nickname, raw_text)` 投递至 `http://127.0.0.1:18765/command`（若启用 Token，设置 `SANDBOX_GATEWAY_TOKEN`）。
- **默认风控**：游戏端默认关闭付费 `L1` 有界环境事件（`ENABLE_L1_PAID_EVENTS=0`），首发冷启动期仅开放 `L0` 免费互动与局间投票。
