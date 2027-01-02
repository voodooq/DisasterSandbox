# DisasterSandbox Architecture Guardrails

> 放置于 `<repo_path>/.architect/guardrails.md`，由 `dev-architect-kit` 在架构规划与评审阶段自动发现并加载。

## 1. 核心架构红线（不可破坏）
- **静态 System Prompt 字节级锁定**：严禁擅自改动 `Core.LLMBridge/DualTrackLLMClient.cs` 中的 `StaticSingleStreamingSystemPrompt`：
  - 常量字符串 UTF-8 值 SHA-256：`FCC1EE29B882E8BDC46E458A2A7851482A8CCAA9E0DF772C818294D3506EF699`（与多处单测硬锁基线一致）
  - 源码声明块（规范化 LF 后）SHA-256：`8083848201454a632de244f30f3d167da13b4037226ce4b1bb5ff73a59408b33`（由 `.architect/rules.json` 自动校验）
  - 动态角色设定、火种传承与条件提示一律走 `user JSON`。
- **`runs_summary.csv` 严格 41 列结构**：严禁增删或改名 `Core.Simulation/Analytics/RunTelemetryLogger.cs` 中 `SummaryCsvHeaders` 的 41 个字段；新增埋点指标仅写入 `.jsonl` 黑匣子事件。
- **物理诚实与零伪造**：严禁绕过 `28m` 协同、实体装备、有限物资守恒或顺序锁门禁；严禁硬编码密钥、Token、真实 RTMP 推流码或私密配置。
- **合规安全**：所有上屏文案、播报、独白、横幅与墓志铭均须经过 `BroadcastContentGuard` 清洗。

## 2. 呈现层与跨平台运维约束
- **3D 建筑零汉字、零 Emoji**：3D 门头牌与顶部状态微标必须采用纯程序化 3D 几何体或 C# 内存绘制纯图形 `ImageTexture`，确保 Linux `Xvfb + llvmpipe` 无字体乱码。
- **纯 CPU 兼容**：新增着色器、粒子与场景逻辑必须兼容 `--rendering-driver opengl3`（`gl_compatibility`）与 `--cloud-cpu-lite`。
- **脚本编码规范**：所有 `*.sh` 严格保持纯 Unix `LF`（无 CR）；`scripts/pack_live_docker.ps1` 保持 `UTF-8 with BOM`。

## 3. 锁定资产与禁改/禁提交路径
- `.env`、`live-docker/.env`、`*.env`、`*.env.local`、`secrets.json`：严禁读取回显或纳入 Git 改动。
- `raw_audio/*`、`live-docker/data/*`：原始大音频与运行期挂载数据严禁提交或误改。
- `Engine.Presentation/nuget.config`：本机离线包配置，严禁纳入仓库提交。
- `.architect/inbox/`、`.architect/outbox/`：临时交接包目录，已加入 `.gitignore`。

## 4. 验收与测试基线
- 涉及 C# / 仿真 / 呈现层改动时，提交复核前必须通过 `run_verified_check`（`dotnet_test` 与 `dotnet_build`）。
- 复核前 `dev-architect-kit:check_guardrails` 必须返回 `passed: true`。
- 全程严禁自动执行 `git push` 或强杀用户正在运行的游戏进程。
