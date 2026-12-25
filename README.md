# 3D AI Disaster Sandbox（3D 全员独立 AI 人格灾难演化沙盒）

[![在线官网](https://img.shields.io/badge/在线官网-disaster--sandbox.pisa.world-38BDF8?style=flat-square)](https://disaster-sandbox.pisa.world)
[![单机版下载](https://img.shields.io/github/v/release/voodooq/DisasterSandbox?label=%E5%8D%95%E6%9C%BA%E7%89%88%E4%B8%8B%E8%BD%BD&color=F59E0B&style=flat-square)](https://github.com/voodooq/DisasterSandbox/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-10B981?style=flat-square)](LICENSE)
[![Tests](https://img.shields.io/badge/xUnit-102%2F102_passing-10B981?style=flat-square)](#三-快速运行指南)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Godot](https://img.shields.io/badge/Godot-4.x_.NET-478CBF?style=flat-square)](https://godotengine.org/)

> **🌐 在线官网：[https://disaster-sandbox.pisa.world](https://disaster-sandbox.pisa.world)**（亦可访问 [disaster-sandbox.pages.dev](https://disaster-sandbox.pages.dev)）
>
> **📦 独立单机版下载（免装 Godot / .NET）：[前往 GitHub Releases 最新下载页](https://github.com/voodooq/DisasterSandbox/releases/latest)**

一款基于 **纯 C# 物理模拟内核 + 多模态异步大语言模型（LLM）大脑 + Godot 4 (.NET) 3D 表现层** 构建的 **全员独立 AI 人格社会灾难沙盒**。50 位独立 AI 灵魂在无限随机灾难中**零玩家干预、全凭自主推理求生**：自建防空洞、四向逃离灾区、交互推举 KOL 或单打独斗、互助施救或抢夺、灾前联手解谜、跨轮传承老兵记忆。

### 🚀 独立单机版开箱下载（推荐普通玩家）

不想配置开发环境？直接前往 **[GitHub Releases 最新版本页](https://github.com/voodooq/DisasterSandbox/releases/latest)** 下载绿色免安装单机包（由 GitHub Actions 自动通过全部 102 项单测后构建，附 `SHA256SUMS.txt` 校验）：

| 平台 | 架构支持 | 当前版本直链（v1.2.0） | 开箱说明 |
| :--- | :--- | :--- | :--- |
| **Windows** | Windows 10 / 11 (x64) | [DisasterSandbox-v1.2.0-Windows-x64.zip](https://github.com/voodooq/DisasterSandbox/releases/download/v1.2.0/DisasterSandbox-v1.2.0-Windows-x64.zip)（74.12 MB） | 解压双击 `DisasterSandbox.exe` 或内置 `.bat`（含本地大模型 / 云端 API / 离线演示模板） |
| **macOS** | Apple Silicon M1–M4 + Intel | [DisasterSandbox-v1.2.0-macOS-Universal.zip](https://github.com/voodooq/DisasterSandbox/releases/download/v1.2.0/DisasterSandbox-v1.2.0-macOS-Universal.zip)（124.49 MB） | 解压后首次运行在终端执行 `xattr -dr com.apple.quarantine DisasterSandbox.app` 即可启动 |

> **开源仓库精简声明**：本仓库**仅包含纯开发源代码、Shader、单文件官网、实机界面截图与基础配置**，不包含任何 API Key、本机运行环境、运行期演化存档或第三方 3D 模型皮肤包。即使不下载任何皮肤包，项目也会自动启用内置程序化低模兜底正常启动；如需更精美的 Low-Poly 视觉表现，可按下方指引自行免费下载 CC0 皮肤包放入对应目录即可自动生效。
>
> **项目展示官网**：零构建依赖的单文件介绍网站位于 [`docs/index.html`](docs/index.html)，已部署于 **[disaster-sandbox.pisa.world](https://disaster-sandbox.pisa.world)**（Cloudflare Pages；含交互式 AI 演化遥测台、实机大图灯箱、亮/暗双主题与一键复制指南）。自行部署：在 Cloudflare Pages 关联本仓库并将 **Build output directory** 设为 `docs`（构建命令留空），或直接上传 `docs/index.html`。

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
- **核心实验目的**：真实模拟重大灾难降临时，不同年龄、性别、体型、性格与职业的独立 AI 人格如何遵循 **「生存第一原则：先保自己活下去，余力之下让更多人活下来」** 自主求生，甚至**通过齐心协力在灾难爆发前彻底化解危机**。无论是单打独斗、自建防空洞囤粮固守、多向突围逃离灾难地、寻找车队撤离、交互推举 KOL 抱团、抢夺资源或互助施救，还是找专家碰头解谜与外交谈判，全部由 AI 自己推理拍板，**玩家零干预，仅作为纯粹观察者**；
- **1 人 1 次 · 真 SSE 流式思考（`stream: true`）**：彻底告别批量调用与同帧集体刷屏——每次只调用 1 位独立 AI 灵魂，3D 头顶气泡、右侧透视面板与底部「⚡ 实时流式思考栏」同步逐字浮现；支持本地单模型（如 `Qwen4-35B-A3B` / `llama-server` / Ollama，实测 8K 上下文稳守零溢出）与云端 OpenAI/Gemini 兼容 API；
- **完全自主行走路线与空间决策（`movePlan`）**：AI 拥有真实城市坐标、五方位实时灾情侦察（`sectorHazard`）与周边同行位置感知，可自由决定去找某位专家面对面沟通（`goto_npc`）、前往任意自由坐标（`goto_point`）、多向逃离或选择地标（`goto_landmark`）并自定路线风格（`road_orderly` 循路 / `shortcut_offroad` 抄近道 / `detour_safe` 安全绕行）。

### 2. 灵活多元求生：自建防空洞 × 四向逃离灾难地 × 粮草工具硬约束
- **打破「死磕地图角落」的单一套路**：系统实时监测 **北 / 南 / 东 / 西 / 中** 五方位灾情并向 AI 开放地图四向边界出口（北山通道、南城高速、东郊公路、西郊乡道）与全城任意可行地段的建造权；
- **自建物理防空洞与抗灾庇护所（`BuiltShelter`）**：AI 可消耗真实物资/公粮或工具耐久，自发建造 4 类专长掩体——**加固防空洞（抗爆防冲击）**、**密闭防毒舱（抗毒雾瘟疫）**、**抗寒隔热营（抗极温省粮）**、**防火防尸堡（防火阻尸）**，支持自由命名、多人共享、协作加固与建立掩体公共粮仓；3D 场景实时渲染半埋装甲穹顶、庇护范围光圈与耐久状态灯（承受强灾真实磨损，无人维护会被打穿坍塌，断粮同样会饿死！）；
- **四向边界逃离受灾城市**：抵达任意未受重灾封锁的边界出口且携带 **≥ 1.2 天长途口粮**（持机动工具降至 0.85 天）或乘坐有油逃生车辆，即可彻底逃离灾难地，不再被迫滞留城内。

### 3. 人口学认知抗性分化 × 5 类伤病困境与人性互助
- **年龄、性别与体型真实分化**：全城 NPC 覆盖 **少年（12–17岁）/ 青年（18–34岁）/ 中年（35–54岁）/ 长者（55–76岁）** 四代、均衡男女比例与 **纤瘦 / 匀称 / 健壮 / 敦实** 4 种体型，姓名与职业自然贴合（并精准映射至 3D 男女分池模型与身高肩宽缩放）；
  - **生理抗性与代谢权衡**：健壮青壮年移速更快、抗灾减伤与徒手力量更强，但耗粮偏高；少年与高龄长者较脆弱易感、步速偏慢，但更耐省粮，高度依赖掩体、工具或同伴护送施救；
  - **对外界认知差异**：少年/青年对社交喊话响应更快、更易受群体恐慌传染；长者阅历更深、怀疑论基线更高、更看重官方广播与亲身经验；
- **5 类突发伤病困境与互助/抢夺**：包含 **意外割伤持续流血致死**、**废墟重物压困**、**断粮求援/暴力抢夺**、**瘟疫/异变感染** 与 **急性惊恐僵直**；AI 自主发起 `aidAction`（急救止血、分粮、拉脱废墟、心理安抚、共享工具或危难呼救），在保住自身底线的前提下决定是否施以援手。

### 4. 22 类全谱系 AI 动态灾难 × 电影级 3D 演出 × 4 档动态危机解谜
- **全谱系 AI 自由原创随机灾难（零固定剧本）**：覆盖 **火山爆发、大地震、超级海啸、特大洪水、暴风雪与极寒、极端酷热干旱、全城大饥荒缺粮、瘟疫与变异病毒、丧尸围城、外星舰队入侵、国家全面战争轰炸、核弹袭击与核辐射尘、超级龙卷风、太阳风暴 EMP、近地陨石雨与化工/孢子异变** 等 22 类物理联动灾变，叠加 7 种动态覆盖形态、30%–100% 随机覆盖范围与 35% 概率双灾复合；
- **电影级 3D 灾害演出**：内置体积翻滚云海 Shader、全场景天空日光空气雾演进、1,100 枚 3D 天气降水流、320m 高空斜坠陨石弹道、240m 锯齿分支闪电、175m 弯曲旋转龙卷风漏斗柱与距离衰减震屏；
- **按灾难物理烈度动态分级的 4 档「灾前危机解谜」与物理执行摩擦**：依据灾难覆盖率、多维伤害与是否双灾复合自动映射 **Ⅰ~Ⅳ 级**（`3~6` 步、`8~18` 条含待证伪噪点线索），开放前序维度并行推进、单次进度封顶强制多轮接力验证，并在最终执行步引入真实物理部署倒计时（`1.5h–3.5h`；若未赶在灾爆前完工，已完成进度仍会按比例真实削弱初始灾场最高 `35%`）；
- **载具 vs 行人真实博弈**：汽车速度快、可避火绕路并撞开丧尸，但耗汽油（没油抛锚全员下车）、易堵死且易在火海/炮火下油箱殉爆；行人平时循人行道秩序行进，近身遇险可灵活跨空地切往安全道路。

### 5. 按需局部多模态看图、交互共决 KOL 与开放式自由造物
- **按需局部精准看图（ROI Vision）**：平时 0 图片极速纯文本流式推演，仅当 NPC 遭遇神秘物证图或局部险境/装备特写时才发送轻量 224×224 局部画面（纯文本模型自动无感降级）；
- **交互共决是否诞生 KOL（拒绝硬塞）**：废除空手自封光杆 KOL——公开倡议获同伴响应或获多方推举才成团，支持自由卸任单干、结盟互济、暗夜劫粮、舆论抹黑与背刺，且受公共粮仓约束；
- **开放式 AI 自由发明武器与工具（`CraftedTool`）**：不设道具白名单，由 AI 结合职业自由构思工具名与制造原理，映射至 5 维物理效果（灭火阻燃、医疗防毒、近战反杀僵尸、防爆护盾、抛锚车现场补油）真实生效；
- **底部全城动态广场**：汇总带 12 款矢量表情贴纸的 `@回复` 互动、互助施救、建防空洞、抢粮冲突、派系权谋与每一位遇难者的精确死因。

### 6. 取消上帝自动归档 → 末日物理留痕、跨世代废墟考古与老兵传承
- **观察者战报与世界内资料馆彻底解耦**：`DisasterArchiveLibrary.json` 降级为纯玩家复盘战报，NPC 无法读取上帝视角统计；市中心「📚 城市资料馆」仅收录由生还者带出或由后世考古发掘并送回入库的真实传世遗物（`CivilizationRelicBank.json`），若全员覆灭且无可读物理载体扛过灾难，则发生真实文明断代；
- **4 类物理留痕载体 × 四维抗毁 × 确定性残缺风化**：灾后处于绝境的 NPC 可自主选择暂停逃生、消耗体力封存遗言（**掩体密封盒**抗火毒 EMP 怕塌陷、**循环无线电信标**远距可截获怕 EMP、**托付手记**随受托人逃生 100% 入馆、**原址刻字**零门槛但最易损）；每跨 1 世自然风化衰减，中度损毁呈现 `[焦黑无法辨认]` / `[电波滋啦中断]` / `[风化缺字]` 等确定性残缺，3D 地图废墟信标支持点击查看并由新世代 NPC 实地发掘；
- **幸存者保留记忆回归（保留 30% 新人更替）× 三大终局**：幸存老兵（最多占总人口 70%）保留人格与教训回归下一轮，灾前化解局单独归因「协作破局」，完整支持 **🌟 灾前化解危机** / **🏆 人类文明幸存** / **☠️ 灾难一方获胜** 三大终局复盘。

---

## 项目目录结构

```text
DisasterSandbox/
├── DisasterSandbox.sln                # .NET 解决方案（内核 + LLM 桥 + 无头压测 + 单元测试）
├── Core.Simulation/                   # 纯 C# (.NET 8) 无头核心模拟引擎
│   ├── Agents/                        # NPC 人口学(年龄/性别/体型)、外观基因、载具数据模型
│   ├── Analytics/                     # 三大终局复盘报告、O(1) 两级索引资料馆与老兵传承仓库
│   ├── BeliefSystem/                  # 年龄分化认知传播、交互共决 KOL、物资经济与外交权谋
│   ├── Config/                        # 三档地图/人口规模预设
│   ├── Crises/                        # 动态随机灾前危机解谜与自由路线规划模型
│   ├── Disasters/                     # 经典五大灾难 + 无限 AI 原创程序化多维灾难引擎
│   ├── Spatial/                       # 空间哈希网格、导航网格与 128×128 避火流场
│   ├── Traffic/                       # 有向路网、Dijkstra 撤离最短路与 BPR 拥堵模型
│   ├── UtilityAI/                     # 效用函数评分器（兼容传统无头压测模式）
│   └── World/                         # 有机弯曲城市路网、多地形高度场与自建防空洞/庇护所
├── Core.LLMBridge/                    # 纯 C# (.NET 8) 单人 SSE 流式双轨 LLM 客户端与 TriggerGate
├── Sandbox.HeadlessRunner/            # 控制台无头演示、Benchmark 与蒙特卡洛压测器
├── Core.Simulation.Tests/             # xUnit 自动化单元测试（102/102 全量通过）
├── ConfigData/                        # 灾难与世界预设 JSON 数据
├── docs/                              # 单文件官网 index.html（Cloudflare Pages）与实机截图
├── release-assets/                    # Windows / macOS 独立单机版零隐私启动脚本与说明模板
├── .github/workflows/release.yml      # GitHub Actions 自动化单测与双端单机版打包发布流水线
└── Engine.Presentation/               # Godot 4 (.NET) 3D 表现层、GPU Shader 与零重叠战术 HUD
    ├── Scenes/MainSandbox.tscn        # 3D 主场景
    ├── Scripts/                       # 主编排器、鼠标相机、男女分池人群/防空洞渲染、电影级 VFX 与气泡池
    ├── Shaders/                       # 体积云海、火焰、浓烟、冲击波、4 通道拟人换肤 Shader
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
