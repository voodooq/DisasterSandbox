# 3D AI Disaster Sandbox（3D 全员独立 AI 人格灾难演化沙盒）

[![在线官网](https://img.shields.io/badge/在线官网-disaster--sandbox.pisa.world-38BDF8?style=flat-square)](https://disaster-sandbox.pisa.world)
[![单机版下载](https://img.shields.io/github/v/release/voodooq/DisasterSandbox?label=%E5%8D%95%E6%9C%BA%E7%89%88%E4%B8%8B%E8%BD%BD&color=F59E0B&style=flat-square)](https://github.com/voodooq/DisasterSandbox/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-10B981?style=flat-square)](LICENSE)
[![Tests](https://img.shields.io/badge/xUnit-270%2F270_passing-10B981?style=flat-square)](#三-快速运行指南)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Godot](https://img.shields.io/badge/Godot-4.x_.NET-478CBF?style=flat-square)](https://godotengine.org/)

> **🌐 在线官网：[https://disaster-sandbox.pisa.world](https://disaster-sandbox.pisa.world)**（亦可访问 [disaster-sandbox.pages.dev](https://disaster-sandbox.pages.dev)）
>
> **📦 独立单机版下载（免装 Godot / .NET）：[前往 GitHub Releases 最新下载页](https://github.com/voodooq/DisasterSandbox/releases/latest)**

一款基于 **纯 C# 物理模拟内核 + 多模态异步大语言模型（LLM）大脑 + Godot 4 (.NET) 3D 表现层** 构建的 **全员独立 AI 人格社会灾难沙盒**。24–50 位独立 AI 灵魂在 **V2-A 背山面海立体微缩沙盘** 与 **22 类动态灾难 + 5 大 Quaternius 巨兽原型** 中**零玩家干预、自由自主推理求生**：支持 **可选 POV 性格主角与死亡局内/跨局薪火传承**（6 大原型、四段成长弧光、动态羁绊签、内心 OS × 开口发言双轨特写字幕、免费 L0 `#活 / #传火` 宿命竞猜与传记级高光串联）、**「暗流」破坏者（内奸）博弈**、**全灾种 6s 登场 / 4s 满破拦截电影级演出**、**P2/P3 16:9 纯净观演与红蓝 PK 互动**、**NVIDIA NIM 双 Key 容灾**、**无边框真全屏与 24×7 无人值守自动连播**、郊区可进入地堡、停机坪 8 座应急直升机与跨世代废墟考古。

### 🚀 独立单机版开箱下载（推荐普通玩家）

不想配置开发环境？直接前往 **[GitHub Releases 最新版本页](https://github.com/voodooq/DisasterSandbox/releases/latest)** 下载绿色免安装单机包（已内置全套精简 Kenney & Quaternius CC0 3D 皮肤资产，开箱即享微缩战场与 5 大真实怪兽模型；附 `SHA256SUMS.txt` 校验）：

| 平台 | 架构支持 | 当前预发布直链（v1.4.0-rc5） | 开箱说明 |
| :--- | :--- | :--- | :--- |
| **Windows** | Windows 10 / 11 (x64) | [DisasterSandbox-v1.4.0-rc5-Windows-x64.zip](https://github.com/voodooq/DisasterSandbox/releases/download/v1.4.0-rc5/DisasterSandbox-v1.4.0-rc5-Windows-x64.zip) | 解压双击 `DisasterSandbox.exe` 或内置 `.bat`（默认无边框真全屏，`F11` 切换窗口，`F2` 切换科研 UI） |
| **macOS** | Apple Silicon M1–M4 + Intel | [DisasterSandbox-v1.4.0-rc5-macOS-Universal.zip](https://github.com/voodooq/DisasterSandbox/releases/download/v1.4.0-rc5/DisasterSandbox-v1.4.0-rc5-macOS-Universal.zip) | 解压后首次运行在终端执行 `xattr -dr com.apple.quarantine DisasterSandbox.app` 即可启动 |
| **Linux** | Ubuntu 22.04+ (x64, 自包含 .NET 10) | [DisasterSandbox-v1.4.0-rc5-Linux-x64.zip](https://github.com/voodooq/DisasterSandbox/releases/download/v1.4.0-rc5/DisasterSandbox-v1.4.0-rc5-Linux-x64.zip) | 专为 4核8G 纯 CPU 云端 24×7 推流打造，配合 `live-docker/` 一键启动 |

> **开源仓库精简与皮肤声明**：本仓库包含完整源码、Shader、单文件官网、实机截图、**精简内置的 Kenney CC0 3D 皮肤资产（~7.1 MB）**以及 **7 个核心 Quaternius Ultimate Monsters CC0 怪兽资产（~5.8 MB）**，不包含任何 API Key、测试日志 `test_logs/` 或运行期演化存档。无论是克隆源码还是下载单机 Release 包，开箱即可直接体验完整微缩战场与怪兽入侵！
>
> **项目展示官网**：零构建依赖的单文件介绍网站位于 [`docs/index.html`](docs/index.html)，已部署于 **[disaster-sandbox.pisa.world](https://disaster-sandbox.pisa.world)**（Cloudflare Pages；含交互式 AI 演化遥测台、实机大图灯箱、亮/暗双主题与一键复制指南）。自行部署：在 Cloudflare Pages 关联本仓库并将 **Build output directory** 设为 `docs`（构建命令留空），或直接上传 `docs/index.html`。

---

## 实机运行界面预览

### 1. 正交方格 3D 现代都市全景 × 北山无缝通道 × 城郊 8 座应急停机坪
> 基于 Kenney `City Kit (Roads)` 4-bit 邻接掩码模块化拼路的全新正交方格街区：中央矩形公园矗立着「📚 城市抗灾资料馆」，三条北上大道以挖方路基连续爬坡直抵北山安全区，东南郊区设有唯一可乘机脱离城市的 **8 座固定应急直升机停机坪** 及垂直专用引道。

![正交方格 3D 现代都市全景与城郊应急直升机停机坪](docs/screenshots/01_orthogonal_city_helipad_overview.jpg)

### 2. 近景 3D 街道实景：摩天楼、圆角弯道、红绿灯与市民迎面 `@` 交流破局
> 拉近镜头可见精确对齐 0°/90° 的摩天楼与商业街区、悬臂式红绿灯、现代弧形路灯与克制斑马线；每位独立 AI 灵魂在街道人行道自主穿行，面对面触发实时 `@回复` 气泡互通保密危机线索。

![近景 3D 街道视角与 AI 市民实时气泡对话](docs/screenshots/02_street_view_ai_dialogue.jpg)

### 3. 完整战术观测 HUD：可调思考节拍、单人流式推理与严谨物理裁判
> 左侧面板支持随时切换本地大模型（Ollama / llama-server）与云端 API 并实时调节 5 档思考节拍（`0s ~ 12s`）；右侧展示 50 位独立灵魂的年龄/性别/体型、生理抗性、个人心得与近期记忆；底部动态广场实时播报互助、碰撞与严谨裁判的阶段评估。

![完整战术观测 HUD 双栏与全城实时动态广场](docs/screenshots/03_live_hud_and_crisis_judge.jpg)

### 4. 紧扣本局灾难与居民特性的 3~6 步「灾前隐藏危机线索与自主协作破解」
> 系统结合本局原创灾难的物理机理与城中 24~50 位居民的真实职业/人口学特性，按 **Ⅰ~Ⅳ 级**烈度动态生成 **3~6 步核心化解蓝图与 `8~18` 条含噪点零散线索**（严禁剧透解法）；配合严格顺序锁（`80%`）、同人禁连推、现场 `28m` 协同、实体专业工具、KOL 统一领队门槛与最终物理部署倒计时（`1.5h~3.5h`），难而不死、靠齐心配合偶有奇迹破局。

![灾前隐藏危机线索与 AI 自主破解进度面板](docs/screenshots/04_crisis_clues_panel.jpg)

---

## 核心玩法与系统特性

### 1. 零玩家干预 · 严格单人真 SSE 流式 AI 自主演化（告别批量涌现）
- **核心实验目的**：真实模拟重大灾难降临时，不同年龄、性别、体型、性格与职业的独立 AI 人格如何遵循 **「生存第一原则：先保自己活下去，余力之下让更多人活下来」** 自主求生，甚至**通过齐心协力在灾难爆发前彻底化解危机**。无论是单打独斗、自建防空洞囤粮固守、多向突围逃离灾难地、寻找车队撤离、交互推举 KOL 抱团、抢夺资源或互助施救，还是找专家碰头解谜与外交谈判，全部由 AI 自己推理拍板，**玩家零干预，仅作为纯粹观察者**；
- **1 人 1 次 · 真 SSE 流式思考（`stream: true`）**：彻底告别批量调用与同帧集体刷屏——每次只调用 1 位独立 AI 灵魂，3D 头顶气泡、右侧透视面板与底部「⚡ 实时流式思考栏」同步逐字浮现；支持本地单模型（如 `Qwen4-35B-A3B` / `llama-server` / Ollama，实测 8K 上下文稳守零溢出）与云端 OpenAI/Gemini 兼容 API；
- **完全自主行走路线与空间决策（`movePlan`）**：AI 拥有真实城市坐标、五方位实时灾情侦察（`sectorHazard`）与周边同行位置感知，可自由决定去找某位专家面对面沟通（`goto_npc`）、前往任意自由坐标（`goto_point`）、多向逃离或选择地标（`goto_landmark`）并自定路线风格（`road_orderly` 循路 / `shortcut_offroad` 抄近道 / `detour_safe` 安全绕行）。

### 2. 灵活多元求生：郊区可进入地堡 × 最后 5h 自发抢修 8 座直升机 × 真实物理车流
- **打破「死磕地图角落」与「贴边白嫖逃生」**：取消四边边界免费自动脱离，全城仅在东南郊区设有一处 **8 座固定应急直升机停机坪（每局 1 架次）**；
- **最后 5.0h 自发抢修抢座 + 严格职责隔离**：倒计时进入最后 `5.0h` 窗口后，仅普通非关键市民可自发赶往停机坪协作加油检修并抢占 8 个稀缺座位（**必须先完成检修并加满油 100% 才允许登机**，满员 `8/8` 或临爆 `<= 4h` 启动 `1.2h` 引擎预热起飞，支持带出托付手记 `entrusted_note` 完整入馆）；**KOL 领袖与解题关键人物严禁乘机**，必须留城统筹破局与守城；
- **郊区空旷可进入地堡（`BuiltShelter`）**：所有自建防空地堡自动选址于郊区/旷野开阔草地（远离道路与建筑 `>= 6m`、绝不压马路），市民抵达后真正**进入地堡内部空间驻守**（室外人物隐藏，只有当地堡结构耐久耗尽坍塌时内部人员才会撤出另寻生路！承受强灾真实磨损，断粮同样会饿死）。

### 3. 人口学认知抗性分化 × 5 类伤病困境与人性互助
- **年龄、性别与体型真实分化**：全城 NPC 覆盖 **少年（12–17岁）/ 青年（18–34岁）/ 中年（35–54岁）/ 长者（55–76岁）** 四代、均衡男女比例与 **纤瘦 / 匀称 / 健壮 / 敦实** 4 种体型，姓名与职业自然贴合（并精准映射至 3D 男女分池模型与身高肩宽缩放）；
  - **生理抗性与代谢权衡**：健壮青壮年移速更快、抗灾减伤与徒手力量更强，但耗粮偏高；少年与高龄长者较脆弱易感、步速偏慢，但更耐省粮，高度依赖掩体、工具或同伴护送施救；
  - **对外界认知差异**：少年/青年对社交喊话响应更快、更易受群体恐慌传染；长者阅历更深、怀疑论基线更高、更看重官方广播与亲身经验；
- **5 类突发伤病困境与互助/抢夺**：包含 **意外割伤持续流血致死**、**废墟重物压困**、**断粮求援/暴力抢夺**、**瘟疫/异变感染** 与 **急性惊恐僵直**；AI 自主发起 `aidAction`（急救止血、分粮、拉脱废墟、心理安抚、共享工具或危难呼救），在保住自身底线的前提下决定是否施以援手。

### 4. 22 类全谱系 AI 动态灾难 × 电影级 3D 演出 × 4 档动态危机解谜
- **全谱系 AI 自由原创随机灾难（零固定剧本）**：覆盖 **火山爆发、大地震、超级海啸、特大洪水、暴风雪与极寒、极端酷热干旱、全城大饥荒缺粮、瘟疫与变异病毒、丧尸围城、外星舰队入侵、国家全面战争轰炸、核弹袭击与核辐射尘、超级龙卷风、太阳风暴 EMP、近地陨石雨与化工/孢子异变** 等 22 类物理联动灾变，叠加 7 种动态覆盖形态、30%–100% 随机覆盖范围与 35% 概率双灾复合；
- **电影级 3D 灾害演出**：内置体积翻滚云海 Shader、全场景天空日光空气雾演进、1,100 枚 3D 天气降水流、320m 高空斜坠陨石弹道、240m 锯齿分支闪电、175m 弯曲旋转龙卷风漏斗柱与距离衰减震屏；
- **真实起火点 + 风向风速推进火线（告别全屏瞬时刷火）**：任何含火热属性的灾难爆发时，仅由真实天气或人为诱因（干热雷击、高压线短路、管网爆燃、车辆刮蹭起火等）点燃 1~2 处局部起火点，由实时气象风场（风向 + 风速 `4~20 m/s`）顺风推进活火线并在燃料耗尽后自然衰退成余烬；3D 火焰、浓烟飘向与飞溅火星 100% 绑定实时风场，同时向 AI 同步风向以供避开下风口；
- **结合灾难机理与本局居民特性的 3~6 步「灾前协作解谜」**：按烈度映射 **Ⅰ~Ⅳ 级**（`3~6` 步闭环、`8~18` 条严格命中本城在场居民职业的含噪点线索），引入 **顺序锁 `80%` / 同人禁连推**、**40% 线索前置与 `28m` 现场协同**、**60% 实体专业工具门槛**、**50% 正式 KOL 统一领队门槛**与 **阶梯协作收口（`75%/85%/100%`）**，最终步需经历真实物理部署倒计时（`1.5h–3.5h`；未完工仍按比例真实削弱初始灾场最高 `35%`）；
- **真实续航车流 vs 行人博弈**：校准私家车 ~15km / 救援大巴 ~25km 真实物理续航与双车道自动变道绕开抛锚车，灾前和平期车流保持畅通活跃，载客撤离或临爆/灾期切入真实耗油与抛锚/殉爆博弈；北山通道采用 2 格 40m 纯直道 7.13° 均匀缓坡 + 加密绿草自然护坡（路口 100% 落于平地或山顶平台）。

### 5. 按需局部多模态看图、交互共决 KOL 与开放式自由造物
- **按需局部精准看图（ROI Vision）**：平时 0 图片极速纯文本流式推演，仅当 NPC 遭遇神秘物证图或局部险境/装备特写时才发送轻量 224×224 局部画面（纯文本模型自动无感降级）；
- **交互共决是否诞生 KOL（拒绝硬塞）**：废除空手自封光杆 KOL——公开倡议获同伴响应或获多方推举才成团，支持自由卸任单干、结盟互济、暗夜劫粮、舆论抹黑与背刺，且受公共粮仓约束；
- **开放式 AI 自由发明武器与工具（`CraftedTool`）**：不设道具白名单，由 AI 结合职业自由构思工具名与制造原理，映射至 5 维物理效果（灭火阻燃、医疗防毒、近战反杀僵尸、防爆护盾、抛锚车现场补油）真实生效；
- **底部全城动态广场**：汇总带 12 款矢量表情贴纸的 `@回复` 互动、互助施救、建防空洞、抢粮冲突、派系权谋与每一位遇难者的精确死因。

### 6. 取消上帝自动归档 → 末日物理留痕、跨世代废墟考古与老兵传承
- **观察者战报与世界内资料馆彻底解耦**：`DisasterArchiveLibrary.json` 降级为纯玩家复盘战报，NPC 无法读取上帝视角统计；市中心「📚 城市资料馆」仅收录由生还者带出或由后世考古发掘并送回入库的真实传世遗物（`CivilizationRelicBank.json`），若全员覆灭且无可读物理载体扛过灾难，则发生真实文明断代；
- **4 类物理留痕载体 × 四维抗毁 × 确定性残缺风化**：灾后处于绝境的 NPC 可自主选择暂停逃生、消耗体力封存遗言（**掩体密封盒**抗火毒 EMP 怕塌陷、**循环无线电信标**远距可截获怕 EMP、**托付手记**随受托人逃生 100% 入馆、**原址刻字**零门槛但最易损）；每跨 1 世自然风化衰减，中度损毁呈现 `[焦黑无法辨认]` / `[电波滋啦中断]` / `[风化缺字]` 等确定性残缺，3D 地图废墟信标支持点击查看并由新世代 NPC 实地发掘；
- **幸存者保留记忆回归（心得防锁死新陈代谢 + 30% 新人更替）× 三大终局**：幸存老兵（最多占总人口 70%）带入 1 条核心前世心得回归（空出第 2 槽迎接新灾难），搭配 Bigram 近义句去重与 FIFO 自然淘汰告别全城复读旧模因；完整支持 **🌟 灾前化解危机** / **🏆 人类文明幸存** / **☠️ 灾难一方获胜** 三大终局复盘。

### 7. v1.3.0 重磅新特性：微缩战场 × 全灾种登场演出 × 怪兽入侵 × 24h 无人值守直播
- **V2-A 背山面海立体微缩沙盘**：沿对角线划分西北圆润岩山森林、中部紧凑小镇、东北高台停机坪与东南沙滩/透明树脂切面海湾（海啸动态涨潮、极寒速冻成冰），配合地质剖面底座、无缝桃金影棚底板与 26° 长焦 4 级阴影。
- **全灾种统一 6s 登场 & 4s 满破拦截演出管线（`DisasterOnsetDirector`）**：7 大视觉演出家族覆盖全部内置、原创与怪兽灾种（海啸先退潮再冲岸、极寒 3s 速冻海湾与屋顶、主街地震连爆永久弹坑、火山陨石白烟弧线、磁暴暖光骤灭巨雷、疫病毒雾转枯绿、怪兽 5 原型登场）；配套衰减震屏、FOV 冲击脉冲（`26°→23.5°→26°`）、3.2s 红金/蓝金电影告警标题带与撞击帧 P0 零扣时 34px 目击字幕。
- **Quaternius CC0 全谱系怪兽入侵（`KaijuInvasionModule` & `KaijuRenderer`）**：5 大原型（深海核能巨蜥 `Big/Dino`、泰坦巨猿 `Big/Yeti`、灾厄翼皇 `Flying/Dragon_Evolved`、深渊触手兽 `Flying/Squidle`、深渊母巢兽 `Flying/Armabee_Evolved` + 2.5m 子体 `Flying/Armabee`）；专属 **6 步声呐/频率/次声波驱离蓝图**、T-12h 外围阴影前兆、Ⅳ 级互补双兽隔 `20s` 错峰二连演出，改 `kaiju_roster.json` 即可热换新模型。
- **「暗流」隐藏破坏者（内奸）模式**：支持关闭 / 随机 1~2 名 / 固定 2 名与默认关闭的观察者透视开关；三大动机隔离防泄密、5 种物理破坏、KOL 折算 2 票需同伴附议驱逐并物理清场、终局「暗流真相揭晓」。
- **P2/P3 16:9 纯净观演、红蓝 PK 与 24×7 无人值守自动连播**：默认无边框真全屏（`F11` / `Alt+Enter` 切换窗口，`F2` 切换科研 UI）；全结局（胜利/失败/全灭）动态落幕演出结束后自动加载下一场灾难并预热开跑（演出空档 0 Token 浪费）；内置 `LiveTestPanel.html`（`127.0.0.1:18765`）与怪兽局 12s 高频干扰弹 / 生物信息素狂化对冲。
- **三层 `.bat` 环境变量配置（默认 `mixed` 混合随机）**：
  - `DISASTER_INTENSITY`：`high`（默认 Ⅲ~Ⅳ 级）/ `abyss`（固定 Ⅳ 级）/ `standard`（Ⅱ~Ⅳ 级）/ `full`（Ⅰ~Ⅳ 级）
  - `DISASTER_CATEGORY`：`mixed`（默认，~35% 怪兽 + 65% 自然与其他）/ `natural` / `kaiju` / `other`
  - `DISASTER_TYPE`：留空走大类，或指定 `kaiju_duo`、`kaiju_titan`、`tsunami`、`blizzard`、`nuke` 等单灾种
  - 其他：`POPULATION_COUNT`（`10~50`）、`SABOTEUR_MODE`（`off`/`random`/`fixed2`）、`SABOTEUR_REVEAL`（`0`/`1`）、`AUTO_NEXT_ROUND`（`1`/`0`）、`WINDOW_FULLSCREEN`（`1`/`0`）、`LLM_CLOUD_API_KEYS`（多 Key 轮询防 429）。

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
├── Core.Simulation.Tests/             # xUnit 自动化单元测试（全量通过）
├── ConfigData/                        # 灾难与世界预设 JSON 数据
├── docs/                              # 单文件官网 index.html（Cloudflare Pages）与实机截图
├── release-assets/                    # Windows / macOS 独立单机版零隐私启动脚本与说明模板
├── .github/workflows/release.yml      # GitHub Actions 自动化单测与双端单机版打包发布流水线
└── Engine.Presentation/               # Godot 4 (.NET) 3D 表现层、GPU Shader 与零重叠战术 HUD
    ├── Scenes/MainSandbox.tscn        # 3D 主场景
    ├── Scripts/                       # 主编排器、鼠标相机、男女分池人群/防空洞渲染、电影级 VFX 与气泡池
    ├── Shaders/                       # 体积云海、火焰、浓烟、冲击波、4 通道拟人换肤 Shader
    └── Assets/Models/                 # 内置精简 Kenney CC0 3D 皮肤包（人物/车辆/商业楼/郊区房/正交道路与市政设施）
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

## 二、 内置 3D 皮肤资产与 CC0 致谢（开箱即享完整画面）

> **开箱即用**：本仓库与 GitHub Releases 单机包均已**精简内置全套 5 类 Kenney CC0 1.0 Public Domain 3D 皮肤资产**（共 61 个核心 `.glb` 模型与 5 张 `colormap.png`，仅占 ~7.1 MB），无需手动下载即可直接呈现与上方实机截图完全一致的高质感 Low-Poly 3D 都市画面！

| 资产包名称（Kenney CC0） | 仓库内置目录（`Engine.Presentation/Assets/Models/`） | 覆盖内容 |
| :--- | :--- | :--- |
| **Mini Characters 1** | `Characters/` | 12 款男女市民 + 工人 + 警员 + 专属僵尸 |
| **Car Kit** | `Cars/` | 轿车（`sedan`）、疏散大巴（`van`）、救援消防车（`firetruck`）、越野车（`suv`） |
| **City Kit (Commercial)** | `CityCommercial/` | 摩天写字楼（`building-skyscraper-a~e`）与商业建筑（`building-a~h`） |
| **City Kit (Suburban)** | `CitySuburban/` | 郊区民房（`building-type-a~h`）与树木（`tree-large` / `tree-small`） |
| **City Kit (Roads)** | `Roads/` | 正交模块化路块（直道/斑马线/圆角弯道/丁字/十字/断头路）与红绿灯/弧形路灯/高速龙门牌/电线杆 |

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
- 内置 3D 皮肤包来自 [Kenney](https://kenney.nl/assets)（CC0 1.0 Universal）与 [Quaternius Ultimate Monsters](https://quaternius.com/packs/ultimatemonsters.html)（CC0 1.0 Universal）。
- 本项目开发源代码采用 [MIT License](https://opensource.org/licenses/MIT) 开源。
