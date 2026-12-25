# 3D AI Disaster Sandbox（3D 全员独立 AI 人格灾难演化沙盒）

一款基于 **纯 C# 物理模拟内核 + 多模态异步大语言模型（LLM）大脑 + Godot 4 (.NET) 3D 表现层** 构建的 **全员独立 AI 人格社会灾难沙盒**。

> **开源仓库精简声明**：本仓库**仅包含纯开发源代码、Shader、单文件官网、实机界面截图与基础配置**，不包含任何 API Key、本机运行环境、运行期演化存档或第三方 3D 模型皮肤包。即使不下载任何皮肤包，项目也会自动启用内置程序化低模兜底正常启动；如需更精美的 Low-Poly 视觉表现，可按下方指引自行免费下载 CC0 皮肤包放入对应目录即可自动生效。
>
> **项目展示官网（Cloudflare Pages 单文件即刻部署）**：零构建依赖的单文件介绍网站已内置于 [`docs/index.html`](docs/index.html)（含交互式 AI 演化遥测台、实机大图灯箱、亮/暗双主题与一键复制指南）。在 Cloudflare Pages 关联本仓库并将 **Build output directory** 设为 `docs`（构建命令留空），或直接上传 `docs/index.html` 即可 10 秒全球部署上线。

---

## 实机运行界面预览

### 1. 零干预 3D 城市观察台 & 市中心「📚 城市抗灾资料馆」
> 城市中央环岛广场矗立着暖白蓝金穹顶的 **城市抗灾资料馆**；左侧为纯粹的零干预实验配置与视觉辅助图层（支持开启 **👁️ 多模态自动看图**）；开局仅觉醒 3 位 AI 便已自主涌现出【铁腕先登团】【心安互助会】【末日镜头派】三大风格迥异的原创势力。

![3D 城市俯瞰与市中心抗灾资料馆](docs/screenshots/01_city_library_overview.jpg)

### 2. AI 自主进馆研读、跨世老兵结盟 & 底部实时动态广场
> 第 3 轮演化中：本轮新人业委会主任主动走进资料馆研读历代案例，根据历史数据独立推演出「单干 11% 抱团 27%，必须拉人做防毒面具北撤」；三世老兵建筑工人则自创【独行蜂群策略】与其结盟互通情报；右侧支持滚动查看完整人格、前世记忆与思考链路，底部广场实时滚动发言、`@回复`、争斗冲突与精确死讯。

![AI 自主学习资料馆、跨世结盟与右侧滚动透视](docs/screenshots/02_ai_archive_learning_and_diplomacy.jpg)

### 3. 终局复盘大屏：自制工具战绩、派系博弈与路线存活率对比
> 每局结束后自动评估并归档高存活流程至 `DisasterArchiveLibrary.json`，同步对比 **单打独斗 vs 派系抱团** 与各性格象限存活率，统计自发发明的武器/工具实战生效次数与派系结盟/陷害战绩。

![终局复盘总结与派系胜负榜](docs/screenshots/03_endgame_summary_factions.jpg)

### 4. 幸存者名录 & 跨轮次老兵记忆代际传承
> 全部活下来的幸存者自动封存人格、职业与生死教训至 `SurvivorLineage.json`，点击底部按钮即可携带老兵回归并自动由全新随机市民补满人口，通过顶栏 **「🧬 演化」** 持续追踪“经过多少轮、用哪种自救方式存活人数最多”。

![幸存者名录与跨轮老兵记忆传承](docs/screenshots/04_endgame_survivors_lineage.jpg)

---

## 核心玩法与系统特性

### 1. 零玩家干预 · 严格单人真 SSE 流式 AI 自主演化（告别批量涌现）
- **核心实验目的**：真实模拟重大灾难降临时，不同性格与职业的独立 AI 人格如何依靠自主推理谋求生存、让更多人活下来，甚至**通过齐心协力在灾难爆发前彻底化解危机**。无论是单打独斗、寻找车队撤离、抱团取暖、自立派系、抢夺资源、结盟互济、帮派互斗、自造工具，还是寻找专家碰头解谜与外交和平谈判，全部由 AI 自己推理拍板，**玩家零干预，仅作为纯粹观察者**；
- **1 人 1 次 · 真 SSE 流式思考（`stream: true`）**：彻底告别批量调用与同帧集体刷屏——每次只调用 1 位独立 AI 灵魂，3D 头顶气泡、右侧透视面板与底部「⚡ 实时流式思考栏」同步逐字浮现；支持本地单模型（如 `Qwen4-35B-A3B` / `llama-server` / Ollama）与云端 API，开启看图时默认 **每 5 位流式思考附带 1 次低频看图** 兼顾速度与视觉感知；
- **完全自主行走路线与空间决策（`movePlan`）**：AI 拥有真实城市坐标与周边同行位置感知，可自由决定去找某位专家面对面沟通（`goto_npc`）、前往任意自由坐标（`goto_point`）、选择地标（`goto_landmark`）并自定路线风格（`road_orderly` 循路 / `shortcut_offroad` 抄近道 / `detour_safe` 安全绕行）。

### 1.5 动态随机「灾前化解危机」机制（不写死剧本 · 齐心可免灾）
- **每局本地大模型动态生成 3 步隐藏难题**：根据本局灾难与 50 位 NPC 实际职业随机原创一套灾前化解蓝图（如医学溯源与研制阻断药剂、信号破译与组装应答装置、跨派系外交和平谈判、管网抢修泄压等），**局中对 NPC 与观察者全程保密**；
- **碎片线索分发与面对面交流摸索**：初始仅将 2~3 条互不完整的碎片秘密交给少数专业 NPC，必须通过公开分享或面对面 18m 内碰头互通线索、协作推进，并由客观条件 + 本地大模型裁判评估进展；若倒计时前完成全部步骤，触发第 3 种史诗终局 **「🌟 人类齐心奇迹 — 灾前成功化解危机！」**；若互相猜忌内斗，灾难照常降临，终局时揭晓完整隐藏蓝图！

### 2. 多模态视觉感知、底部实时争斗/死讯广场与图片表情包
- **真多模态图片识别（Vision）**：开启「👁️ 多模态自动看图」后自动低频截取轻量化 3D 视口画面发送给视觉大模型，让 NPC 和 KOL 真正“亲眼看见”当前街道火势、堵车、人群分布与底部实时动态（纯文本模型自动无感降级）；
- **全城互动、争斗与死讯实时广场**：底部 **「💬 全城实时动态·互动·争斗与死讯广场」** 不仅展示带 12 款彩色矢量图片表情贴纸的 NPC/KOL 发言与 `@回复`，还会以高对比色彩实时播报 **☠️ 每一位 NPC 的遇难/尸变与精确死因**、**⚔️ 掠夺者抢粮冲突与持械反击**、**🗡️ 派系劫粮/抹黑/祸水东引/背刺**、**🤝 结盟/入伙/脱离** 及 **🛠️ 造物/进馆研读**，并同步截断为最多 5 条 `recentEvents` 反馈给其他 AI 趋利避害。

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

## 四、 3D 纯观察者交互操作说明

- **镜头移动（全鼠标单手操作，零玩家干预）**：
  - **左键按住拖拽**：抓地平移视角（若正处于聚焦跟拍状态则自动解除锁定）；
  - **左键单击**：纯观察聚焦并平滑跟拍任意 NPC，右侧面板展示其独立人格、前世记忆、资料馆研读状态、余粮、装备与 AI 实时思考，绝不干涉其决策时序；
  - **右键或中键拖拽**：围绕焦点旋转与调整俯仰角；
  - **鼠标滚轮**：无级缩放视角（近观街道人群 ↔ 高空俯瞰全城火海、资料馆与车流）。
- **核心界面功能**：
  - **顶栏**：显示当前演化轮次、老兵/新人占比、灾难类型、觉醒进度与进馆学习人数；支持暂停/继续、**0.25x ~ 12x** 变速、高分屏字号（标准/大/特大），并可随时打开 **「📚 资料馆」**、**「🧬 演化」** 与 **「📊 终局总结」** 大屏；
  - **顶部突发快讯横幅**：实时播报黑天鹅意外、资料馆研读、自造工具与 KOL 结盟/暗算事件，点 **「📍定位」** 一键飞往现场；
  - **左侧实验设定台（零干预）**：支持抽取 **「🎲 随机灾难」** 或指定单一/复合灾难、调整 24/40/50 位独立 AI 规模与 KOL 上限、切换视觉辅助图层（状态光环 / 路况热力）、切换本地高智商大模型（如 `Qwen4-35B-A3B` / Ollama）或云端 API 与多模态自动看图开关；
  - **右侧全高可滚动势力与透视面板**：上方展示可滚动的全城 KOL 势力榜（点击名字直接飞镜头跟拍），下方配有独立滚动条完整查阅该 NPC 的人格、跨世记忆、决策独白与最近 6 条记忆；
  - **底部实时动态与死讯广场**：汇总 NPC/KOL `@回复` 对话、图片表情贴纸、抢粮争斗、派系暗算与精确死亡播报，点击任意条目直飞现场。

---

## 致谢与协议

- 3D 引擎基于开源的 [Godot Engine](https://godotengine.org/)（MIT License）。
- 推荐的外部可选 3D 皮肤包来自 [Kenney](https://kenney.nl/assets)（CC0 1.0 Universal）。
- 本项目开发源代码采用 [MIT License](https://opensource.org/licenses/MIT) 开源。
