# 3D AI Disaster Sandbox（3D 全员独立 AI 人格灾难演化沙盒）

一款基于 **纯 C# 物理模拟内核 + 多模态异步大语言模型（LLM）大脑 + Godot 4 (.NET) 3D 表现层** 构建的 **全员独立 AI 人格社会灾难沙盒**。

> **开源仓库精简声明**：本仓库**仅包含纯开发源代码、Shader 与基础配置**，不包含任何 API Key、本机运行环境或第三方 3D 模型皮肤包。即使不下载任何皮肤包，项目也会自动启用内置程序化低模兜底正常启动；如需更精美的 Low-Poly 视觉表现，可按下方指引自行免费下载 CC0 皮肤包放入对应目录即可自动生效。

---

## 核心玩法与系统特性

### 1. 零玩家干预 · 全员独立 AI 人格灾难自救实验（默认 50 人纯 AI 社区）
- **核心实验目的**：真实模拟重大灾难降临时，不同性格与职业的独立 AI 人格如何依靠自主推理谋求生存、让更多人活下来。无论是**单打独斗、寻找车队撤离、抱团取暖、自立派系、抢夺资源、结盟互济、帮派互斗还是自造防灾工具**，全部由 AI 自己推理拍板，**玩家零干预，仅作为纯粹观察者**；
- **每位 NPC 都是独立思考的真实 AI 灵魂**：可选 **24 / 40 / 50 位独立 AI 人格**（默认 50 人），每人拥有不重名的随机中文姓名、40 种真实社会职业（急诊科医生、消防指挥员、外卖骑手、超市老板、自媒体博主、退伍军人、结构工程师等）以及由大模型首次觉醒亲手生成的专属人格档案（`PersonaBio`）；
- **100% AI 自主决策，告别公式脚本**：关闭 Utility AI 数学算分、概率洗脑、随机骰子外交以及一切玩家上帝干预按钮；
- **全员多元轮询 + 慢放跟拍观察**：支持本地单模型（如 `Qwen4-35B-A3B` / `llama-server` / Ollama）与云端 OpenAI 兼容 API（如 Gemini），支持 **`0.25x / 0.5x` 慢放** 与点击任意 NPC/KOL 平滑镜头跟拍。

### 2. 多模态视觉感知、NPC/KOL `@回复` 聊天广场与图片表情包
- **真多模态图片识别（Vision）**：开启「👁️ 多模态自动看图」后自动低频截取轻量化 3D 视口画面发送给视觉大模型，让 NPC 和 KOL 真正“亲眼看见”当前街道火势、堵车与人群分布（纯文本模型自动无感降级）；
- **实时 `@回复` 社交网络与 12 款彩色图片表情贴纸**：NPC 与 KOL 互相阅读彼此喊话进行反驳、附和、求救或互怼，3D 头顶气泡与底部 **「💬 全城实时互动广场」** 同步渲染 12 款纯代码生成的彩色矢量图片表情包。

### 3. 开放式 AI 自由武器/工具发明 & 自由 KOL 创派与权谋
- **不限种类的自发发明（`CraftedTool`）**：不设道具白名单！AI 结合 NPC 职业与灾情自由构思任意武器与抗灾工具名及制作原理，通过 5 维通用物理效应（灭火阻燃、医疗防毒救治、近战反杀僵尸、防轰炸/光束护盾、现场给抛锚车加油）在物理世界中真实生效；
- **自由创派与 KOL 上限可配（默认 ≤ 5 人）**：KOL 不局限于固定派系模板，而是结合自身职业、性格与灾情自创主张名与宣言，并在物资经济学（消耗粮食、公粮配给、拉人过多必断粮饿死）约束下由 AI 自主决断结盟、暗夜劫粮、舆论抹黑、祸水东引与盟友背刺。

### 4. 五大随机化灾难、黑天鹅反转与人车生存博弈
- **五大随机灾难 + 局中意外反转**：城市特大火灾、未知致命瘟疫、丧尸围城、战争轰炸、外星人入侵（支持复合叠加）；即使逃进北山安全区也可能突发风向剧变飞火烧山、聚集爆疫、潜伏者尸变、流弹轰炸或外星轨道光束洗地；
- **载具 vs 行人真实博弈**：汽车跑得快、能避火绕路并高速撞飞僵尸，但消耗汽油（没油抛锚全员下车）、堵车动弹不得且更易遭火/爆炸引发油箱殉爆；行人走得慢且耗粮，但平时循人行道秩序行走、近身遇险可灵活脱离道路跨空地切往另一条安全路！

### 5. 城市抗灾资料馆 & 跨轮次幸存者代际传承（自我进化实验）
- **高存活流程自动归档**：每一局演化自动采集关键流程时间轴（KOL 崛起、工具发明、阵营外交、灾难爆发、总撤离、终局结算）；终局自动将高存活典范流程优胜劣汰沉淀至跨局持久化 `DisasterArchiveLibrary.json`（每类灾难保留最高存活 Top 3）；
- **市中心实体「📚 抗灾资料馆」**：在中央环岛广场建有地标级抗灾资料馆建筑，后续轮次的 AI 可完全自主推理决定是否前往（`targetIntent: "library"`）查阅前代高存活案例、有效抗灾工具与避坑教训；
- **幸存者保留记忆进入下一轮 + 新人补满人口**：每局存活下来的幸存者自动保留姓名、职业、性格、专属人格与前世生死记忆（`SurvivorLineage.json`），重开下一轮时作为「🏅多世老兵」回归并由全新随机市民补满人口；内置 **「🧬 跨轮演化分析大屏」**，直观统计经过多少轮达到最高存活以及单打独斗、派系抱团、进馆学习、自造工具与老兵传承中哪种方式存活人数最多！

### 6. 双终局判定与可滚动终局总结大屏
- **☠️ 灾难获胜（`DisasterVictory`）** vs **🏆 人类幸存（`SurvivorsVictory`）**：全员覆灭即刻结束，倒计时与灾后周期走完有活口则弹出终局总结大屏，展示胜出 KOL 势力、死因归因（含断粮饿死）、代表性工具发明与可点击飞镜头定位的幸存者名录。

---

## 项目目录结构

```text
DisasterSandbox/
├── DisasterSandbox.sln                # .NET 解决方案（内核 + LLM 桥 + 无头压测 + 单元测试）
├── Core.Simulation/                   # 纯 C# (.NET 8) 无头核心模拟引擎
│   ├── Agents/                        # NPC、外观基因、载具数据模型
│   ├── Analytics/                     # 双终局复盘报告与幸存者名录生成器
│   ├── BeliefSystem/                  # 信念传播、KOL 受众分化、物资经济与外交权谋
│   ├── Config/                        # 三档地图/人口规模预设
│   ├── Disasters/                     # 五大随机灾难与黑天鹅反转模块
│   ├── Spatial/                       # 空间哈希网格、导航网格与 128×128 避火流场
│   ├── Traffic/                       # 有向路网、Dijkstra 撤离最短路与 BPR 拥堵模型
│   ├── UtilityAI/                     # 效用函数评分器（融合 KOL 思想与 LLM 偏置）
│   └── World/                         # 有机弯曲城市路网与多地形高度场生成器
├── Core.LLMBridge/                    # 纯 C# (.NET 8) 双轨异步 LLM 客户端、TriggerGate 与调度器
├── Sandbox.HeadlessRunner/            # 控制台无头演示、Benchmark 与蒙特卡洛压测器
├── Core.Simulation.Tests/             # xUnit 单元测试（模拟内核、KOL 物资外交、双终局与 Mock LLM）
├── ConfigData/                        # 灾难与世界预设 JSON 数据
└── Engine.Presentation/               # Godot 4 (.NET) 3D 表现层、GPU Shader 与 HUD
    ├── Scenes/MainSandbox.tscn        # 3D 主场景
    ├── Scripts/                       # 主编排器、鼠标相机、贴地世界/人群渲染、VFX 与气泡池
    ├── Shaders/                       # 火焰、浓烟、冲击波、4 通道拟人换肤 Shader
    └── Assets/Models/                 # [可选] 第三方 Kenney 皮肤包放置目录（默认留空自动兜底）
```

---

## 一、 环境准备（需自行下载安装）

1. **Git**：克隆本仓库。
2. **.NET SDK**：
   - 运行无头内核、单元测试与压测：安装 **[.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)**；
   - 编译运行 Godot 4.8 (.NET) 3D 表现层：另需安装 **[.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**（若你使用 Godot 4.3~4.6 .NET 版，可将 `Engine.Presentation/Engine.Presentation.csproj` 中的 `TargetFramework` 改为 `net8.0` 并匹配对应 `Godot.NET.Sdk` 版本号）。
3. **Godot Engine 4.x（务必选择 `.NET` / C# 版本）**：
   - 前往 [Godot 官网](https://godotengine.org/download/) 下载 **Godot Engine - .NET** 绿色压缩包并解压到任意目录；
   - 若使用绿色压缩包且命令行编译提示找不到 `Godot.NET.Sdk`，请将 `Engine.Presentation/nuget.config.example` 复制为 `Engine.Presentation/nuget.config`，把其中的 `GodotLocal` 路径改为你本机解压后的 `GodotSharp/Tools/nupkgs` 目录（`nuget.config` 已被 `.gitignore` 忽略，不会污染 Git）。
4. **（可选）本地免费大模型 Ollama**：
   - 前往 [Ollama 官网](https://ollama.com/) 安装后，拉取轻量模型即可实现 0 成本本地实时 NPC 思考：
     ```bash
     ollama pull qwen2.5:3b
     ```

---

## 二、 可选 3D 皮肤包下载（Kenney CC0 免费资产）

> **提示**：不下载任何皮肤包即可直接运行（引擎会自动使用内置 4 通道拟人低模与程序化建筑/载具兜底渲染）。

如需替换为精致的 Low-Poly 拟人角色、城市建筑与多载具外观，请从 [Kenney Assets](https://kenney.nl/assets) 免费下载以下 4 套 **CC0 协议** 资产包，将包内 `Models/GLB format/` 里的 `.glb` 模型和 `Textures/` 贴图文件夹复制到对应目录即可（启动时自动提取并归一化脚底贴地，无需任何手动配置）：

| 资产包名称 | 放置目录（位于 `Engine.Presentation/Assets/Models/` 下） | 说明 |
| :--- | :--- | :--- |
| **Mini Characters 1** | `Characters/` | 12 款男女市民 + 工人 + 警员 + 专属僵尸 |
| **Car Kit** | `Cars/` | 轿车（`sedan`）、疏散大巴（`van`）、救援消防车（`firetruck`）、越野车（`suv`） |
| **City Kit (Commercial)** | `CityCommercial/` | 摩天写字楼（`building-skyscraper-a~e`）与商业建筑（`building-a~h`） |
| **City Kit (Suburban)** | `CitySuburban/` | 郊区民房（`building-type-a~h`）与树木（`tree-large` / `tree-small`） |

更详细的文件名清单见 [`Engine.Presentation/Assets/Models/README.md`](Engine.Presentation/Assets/Models/README.md)。

---

## 三、 快速运行指南

### 1. 克隆项目并运行全部单元测试（零 Godot 依赖）

```bash
git clone https://github.com/voodooq/DisasterSandbox.git
cd DisasterSandbox
dotnet test DisasterSandbox.sln -c Release
```

### 2. 运行无头核心模拟、性能压测与蒙特卡洛实验

```bash
# 单局完整推演（支持任意组合：fire / plague / zombie / war / alien）
dotnet run --project Sandbox.HeadlessRunner -c Release -- --disasters fire --preset medium --seed 7721
dotnet run --project Sandbox.HeadlessRunner -c Release -- --disasters war,plague --preset medium --seed 4821

# 性能 Benchmark（1,000 NPC + 200 载具连续 3,600 步）
dotnet run --project Sandbox.HeadlessRunner -c Release -- --benchmark --preset medium --disasters fire

# 50 局蒙特卡洛稳定性与胜负分布压测
dotnet run --project Sandbox.HeadlessRunner -c Release -- --disasters alien,fire --montecarlo 50 --preset small
```

### 3. 启动 Godot 4 (.NET) 3D 沙盒画面

1. 打开 Godot 4 (.NET) 编辑器，点击 **导入（Import）**，选择 `Engine.Presentation/project.godot`；
2. 打开主场景 `res://Scenes/MainSandbox.tscn`，按 **F5** 即可运行 3D 沙盒。

#### （可选）通过环境变量接入云端 LLM API（严禁将密钥写入代码）

参考根目录 `.env.example`，在启动 Godot 前通过**当前终端环境变量**注入即可：

**Windows PowerShell：**
```powershell
$env:GEMINI_API_KEY = "你的_API_KEY"
# 或配置任意 OpenAI 兼容服务（DeepSeek / OpenAI 等）：
# $env:LLM_CLOUD_API_KEY = "你的_API_KEY"
# $env:LLM_CLOUD_BASE_URL = "https://api.openai.com/v1"
# $env:LLM_CLOUD_MODEL = "gpt-4o-mini"

& "你的Godot安装路径\Godot_v4.x_mono_win64.exe" --path ".\Engine.Presentation"
```

**macOS / Linux：**
```bash
export GEMINI_API_KEY="你的_API_KEY"
godot-mono --path ./Engine.Presentation
```

未配置云端 Key 时，左侧面板会自动选择 **本地 Ollama** 或可随时切至 **离线演示台词（Mock）** 零成本体验。

---

## 四、 3D 交互操作说明

- **镜头移动（全鼠标单手操作）**：
  - **左键按住拖拽**：抓地平移视角；
  - **左键单击**：拾取任意 NPC 透视其记忆/余粮/AI 内心独白，并立即触发 P0 优先发言；
  - **右键或中键拖拽**：围绕焦点旋转与调整俯仰角；
  - **鼠标滚轮**：无级缩放视角（近观街道人群 ↔ 高空俯瞰全城火海与车流）。
- **核心界面功能**：
  - **顶栏**：切换暂停/继续、**1x ~ 24x** 极速倍速、高分屏字号（标准/大/特大），终局后可随时点 **「📊 终局总结」** 重新查阅大屏复盘；
  - **顶部突发快讯横幅**：实时播报黑天鹅意外与 KOL 结盟/劫粮/暗算事件，点 **「📍定位」** 一键飞往现场；
  - **左侧控制台**：切换 5 大灾难与 3 档规模、发布官方预警/投放谣言、引爆/轨道光束测试、**册封选中 NPC 为自定义 KOL**、切换双轨 LLM；
  - **右侧势力与透视面板**：展示全城 Top 5 KOL 势力榜（人数、公粮、缺粮警报、同盟标记），**点击排行榜名字直接飞镜头定位该 KOL**。

---

## 致谢与协议

- 3D 引擎基于开源的 [Godot Engine](https://godotengine.org/)（MIT License）。
- 推荐的外部可选 3D 皮肤包来自 [Kenney](https://kenney.nl/assets)（CC0 1.0 Universal）。
- 本项目开发源代码采用 [MIT License](https://opensource.org/licenses/MIT) 开源。
