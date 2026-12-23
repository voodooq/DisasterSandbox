# 3D AI Disaster Sandbox（3D AI 社会灾难演化沙盒）

一款基于 **纯 C# 高性能无头模拟内核 + 双轨异步大语言模型（LLM）决策桥 + Godot 4 (.NET) 3D 表现层** 构建的千人级社会灾难涌现沙盒。

> **开源仓库精简声明**：本仓库**仅包含纯开发源代码、Shader 与基础配置**，不包含任何 API Key、本机运行环境或第三方 3D 模型皮肤包。即使不下载任何皮肤包，项目也会自动启用内置程序化低模兜底正常启动；如需更精美的 Low-Poly 视觉表现，可按下方指引自行免费下载 CC0 皮肤包放入对应目录即可自动生效。

---

## 核心玩法与系统特性

### 1. 五大随机化灾难 + 局中「黑天鹅」意外反转
告别固定剧本与“跑到安全区就 100% 稳赢”的套路，每局随机生成灾难起爆点、风向与战线，且局中会触发突发反转并在顶部中央弹出可点击定位的突发快讯横幅：
- **城市特大火灾**：360° 随机风向与 1~2 处起火点，灾后突发风向剧变并可能飞火跨区点燃北山避难林区；
- **未知致命瘟疫**：零号潜伏者随机混入人群与撤离车队，灾后可能在避难营地爆发聚集性超级传播，并随机封控主干道；
- **丧尸围城**：多街区随机爆发零号尸潮，营地潜伏感染者可能突发尸变反扑，丧尸循人群噪音追踪；
- **战争城区轰炸**：炮击战线重心随机漂移，可能发生流弹误炸高地避难营地，留城加固掩体具备强减伤；
- **外星人入侵**：420m 高空轨道能量光束优先锁定全图人群热源最密集的聚集点（含过度扎堆的 KOL 营地）进行洗地打击；
- 支持 **单灾难** 与 **多灾难复合叠加**（如「火灾 + 瘟疫」）。

### 2. KOL 意见领袖分化、势力物资经济学与外交权谋
- **四大派系差异化拉拢**：**秩序撤离派**、**囤货固守派**、**否认辟谣派**、**末日掠夺派** 按市民的性格（风险厌恶、怀疑论、利他度、从众度、权威信任）与职业（医生、警员、工程师、社区领袖）精准拉拢受众，对立性格天然排斥免疫；
- **玩家亲手册封思想**：可左键点选场景中任意 NPC，指定其思想路线与自定义口号册封为 KOL，驱动追随者按你的意志行动；
- **真实物资消耗、断粮叛逃与饿死**：全员持续消耗口粮，KOL 维护势力共享公粮池。囤货与掠夺将余粮汇入公库；若 KOL 盲目拉拢太多人导致公粮耗尽，追随者将爆发**断粮叛逃**，彻底断粮则持续掉血直至**饿死（`Starvation`）**；
- **KOL 结盟与互相陷害**：为了己方势力活到最后，相容派系会自动**结盟**（共享余粮、互不挖墙脚）；敌对派系（乃至极度缺粮时背刺盟友）会发动**暗夜劫粮、舆论黑料瓦解信徒、祸水东引（向对手营地纵火/注噪音热源）**三大权谋。

### 3. 双终局判定与终局总结画面
- **☠️ 灾难一方获胜（`DisasterVictory`）**：任意时刻全城存活人数归零即刻提前结束，展示覆灭耗时、死因归因与代表性遇难者临终遗言；
- **🏆 人类文明幸存（`SurvivorsVictory`）**：倒计时与灾后周期结束时仍有活口，弹出终局复盘大屏，展示**最终胜出的 KOL 势力榜**、结盟/陷害/断粮叛逃统计、全死因（含饿死）与性格象限存活对比，以及**可滚动的幸存者名录（点击条目可直接飞镜头定位到该幸存者）**。

### 4. 高性能模拟内核与真实城市交通秩序
- **零引擎耦合内核**：1,000 NPC + 200 载具全量模拟平均单步耗时 **`~1.1 ms`**（60 FPS 预算占比不足 7%），支持无头 CLI 压测与蒙特卡洛稳定性测试；
- **真实比例有机城市**：中央环岛公园、椭圆外环、弯曲乡间路、弧形高速、北山 S 形盘山公路 + 32×32 建筑空间防穿墙；车辆严格沿贴地道路靠右分道、平滑过弯、遵循 BPR 四次方拥堵模型并在严重死锁后弃车堵路；
- **GPU Shader 视觉特效**：动态摇曳烈焰、火光翻滚浓烟、爆炸冲击波/火星、420m 外星轨道光柱，配合 4 通道拟人换肤 Shader。

### 5. 双轨异步大模型（LLM）与防卡顿熔断护栏
- **三模式实时切换**：支持 **本地免费 Ollama**（如 `qwen2.5:3b` / `7b`）、**云端 OpenAI 兼容 API**（如 Gemini Flash-Lite / DeepSeek / OpenAI）与 **零成本离线演示模式（Mock）**；
- **低成本高响应架构**：内置 `TriggerGate` 优先级门控（P0 玩家点击 > P1 KOL 与关键角色 > P2 重大事件）、单人冷却与 4~6 人批量 JSON 请求，硬超时自动静默熔断降级至 Utility AI，绝不阻塞主线程渲染；
- **实时 3D 头顶喊话气泡**：15 槽位屏幕空间对象池复用，右侧透视面板实时展示 AI 生成的内心独白与行动偏置。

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
