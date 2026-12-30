# 游戏平衡性优化与「暗流」破坏者（内奸）模式实施方案

> 状态：第一期实施中（已按用户拍板合入全部修订约束；第二期暂缓待第一期实机验收后开启）  
> 目标：在不违背本项目核心定位的前提下，彻底解决**线上/本地推理速率失衡、停机坪无人乘坐、超市空跑无粮、持续蔓延灾场减灾失效**四类结构性问题，并引入**100% 由 AI 自主驱动的隐藏破坏者（内奸）模式**，让每一局演化兼具物理诚实、认知深度与人性悬疑。

---

## 一、 不可突破的设计红线

1. **零人为护盘 / 零预设胜率**：不通过硬调伤害、硬塞线索或强压完破率（如硬控 20%）来操纵结果；只修复物理逻辑失真与机制死锁，成败完全由 AI 协作与博弈自然涌现。
2. **字节级保护 `StaticSingleStreamingSystemPrompt`**：绝不在静态系统提示词中塞入动态身份、阶段指令或破坏者提示，确保本地推理（Ollama / Strata / llama.cpp）的 KV Prefix Cache 保持 100% 命中；所有条件化提示与隐藏动机一律走 `user` JSON 字段（`activeHints` / `secretAgenda`）。
3. **100% 纯 AI 决策驱动**：不写“内奸每 2 小时自动破坏一次”或“好人缺粮自动跑超市”的托管脚本；是否伪装、潜伏、破坏、反水、质疑或误杀，全部由各 NPC 自己的大模型推理决定。
4. **物理诚实与可证伪破绽**：任何破坏行为都必须符合空间距离与物理条件，并可能留下客观异常目击；好人 AI 绝不开天眼读身份字段，只能依靠交叉比对与现场证据推理揪出内奸。

---

## 二、 现状问题与源码事实核验

| 问题现象 | 已核查的源码根因 |
| :--- | :--- |
| **线上解谜极快（常全员生还），本地慢模型常完不成** | 1. [LlmRuntimeOptionResolver.cs](file:///e:/work/sanbox/DisasterSandbox/Core.LLMBridge/LlmRuntimeOptionResolver.cs#L101-L135) 最慢时钟被截断在 `56s = 1h`，本地 35B 单次 `16–21s` 时 28h 总共仅能思考 ~80–95 次，而线上 `1.2s/次` 可思考 ~240–260 次（差近 3 倍）；<br>2. 本地单卡执行 `EvaluateCrisisAttemptAsync` 裁判判卷期间，灾前倒计时仍在照常扣除。 |
| **停机坪直升机几乎没人去坐 / 没人修** | 1. 线上局经常在 `T-5.0h` 开放前就 3/3 完破结算；<br>2. [EvacuationHubModels.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/World/EvacuationHubModels.cs#L82-L128) 中能检修飞机的职业（工程/汽修/司机/警察/电工）与 `IsRestrictedFromBoarding` 禁登机名单高度重叠，到 `T-5.0h` 基本全被挡在门外；<br>3. 没专长的普通市民加油要扣个人口粮且冷却慢；<br>4. 灾爆后（`T <= 0`）仍沿用 `crisisStillActive` 禁登机判断，导致灾难已经爆发也无人获准上机。 |
| **部分破坏与阶梯减灾只有“半成品”** | [SimulationEngine.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/SimulationEngine.cs#L678-L742) 的 `StepCrisisDeploymentAndMitigation` 只在引爆瞬间对网格数组乘了一次削弱系数，上限也偏小；对风向火灾、僵尸、瘟疫等持续蔓延灾难，几秒后又会重新铺满。 |
| **超市囤粮实为“空手跑过场”** | 核查 `SimulationEngine.cs` 全部 `SuppliesDays +=` 调用仅 3 处（地堡公粮、同伴赠予、抢粮），市民选择 `HoardSupplies` 走到超市 `SupermarketPoint` 后并无真实发粮与库存扣除逻辑。 |
| **AI 途中容易折返 & 关键情报易遗忘** | AI 思考时缺少当前在途执行进度（如“正驾车距医院仅 55m”）、身边可用车辆与座位数，以及置顶的已知卡点/核心装备坐标（容易被近期对话刷走）。 |

---

## 三、 第一期：游戏平衡优化与 AI 智能升级

### 1. 认知配额双轨时钟（彻底拉平线上 vs 本地）

核心目标：**同一局配置下，无论用 `1.2s` 的线上云端 API 还是 `18s` 的本地 35B，灾前 `T-28h → T-0h` 内全城获得严格等量的思考预算；灾爆后切回真实物理时间；等待本地慢模型期间绝不冻住 3D 画面。**

- **自适应灾前思考配额**：24 人局 **`K = 5`（共 `120` 次主思考）**，50 人局 **`K = 3`（共 `150` 次主思考）**，中间人口线性平滑插值，确保本地灾前控制在 25–30 分钟区间，线上与本地总思考次数严格相等。
- **仅逻辑时钟量挂钩 $\Delta h$**：倒计时、耗粮代谢、最终部署施工与停机坪预热进度严格跟随思考配额 $\Delta h$；**危机裁判判卷（`EvaluateCrisisAttemptAsync`）严格 0 扣时**。
- **防本地等待思考时 3D 画面冻住**：不硬截断人车位移，按近期平均耗时柔和调速保持平滑移动；线上保留每步最低机动窗口（`>= 1.5s`）；灾爆后（`T <= 0`）切回真实物理时钟。
- **可观测回归指标**：`SurvivalReport` 新增 `TotalAiDecisions`、`AvgDecisionsPerAgent`、`PreDisasterThoughtBudget`、`PreDisasterThoughtsCompleted`、`CrisisEvalCalls`、`CrisisEvalSkipped`。

### 2. 解除停机坪修机与登机四重死锁

改动点集中在 [EvacuationHubModels.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/World/EvacuationHubModels.cs) 与 [SimulationEngine.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/SimulationEngine.cs)（停机坪逻辑）：

1. **拆分“整备检修资格”与“登机限制”**：
   - 灾前窗口允许所有机动/维修/交通/退伍背景市民前往停机坪协助检修，不再因为手里有几条线索就禁止修飞机；
   - 灾前登机限制仅保留给：**正式在任 KOL** 与 **当前正持对症装备攻坚的核心主力（最多 3~4 人）**。
2. **加油改用停机坪储油泵**：
   - 前往停机坪整备时，消耗的是**实地停留时间与体力**（驱动储油泵加注燃油），不再强制扣除个人逃命口粮；单人每次有效检修/加油仍保持冷却防瞬满。
3. **动态预警开放窗口**：
   - 默认仍为 `T-5.0h` 开放；若到达 `T-6.5h` 时危机总进度仍 `< 60%`（灾前全破希望渺茫），提前广播开放停机坪备降整备。
4. **灾爆（`T <= 0`）全面放开抢座**：
   - 修复 `crisisStillActive` 未检查 `RemainingCountdownHours > 0f` 的缺陷：一旦灾难正式爆发（灾前阻止失败），立即解除专长与贡献者登机禁令，仅保留真实物理条件（油满 100% + 已检毕 + 8 座先到先得）；
   - 在任 KOL 在灾爆后也可由其性格 AI **自主抉择**“留守掩体护卫追随者”或“弃众乘机逃生”，自然涌现领袖担当或人性背叛戏码。

### 3. 有限库存的真实超市补给

- 在 `SimulationEngine` 中新增城市公共物资池 `SupermarketStockDays`（初始值按人口合理配置，例如 `populationCount × 2.8f` 天粮）与可选的 `HospitalMedStock`（急救包库存）。
- 当存活市民选 `HoardSupplies` 或抵达 `SupermarketPoint` 半径 `22m` 内（且非原地驻守/非乘车高速路过）：
  - 每次停留按冷却（如 `0.6h`）真实领取 `0.8–1.5` 天口粮并从 `SupermarketStockDays` 扣除；
  - 库存归零后立即向全城发布一次 `🛒 超市货架已被搬空` 快讯，并同步给 AI `spatial.supermarketStock`，自然引发余粮共享、交易、建洞统筹或抢粮冲突。
- 避免 `LootSupplies` 与超市抢购无限制造粮，确保全城总粮食守恒。

### 4. 阶梯式减灾作用于灾难持续强度

- 在 [IDisasterModule.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/Disasters/IDisasterModule.cs)（或基类默认属性）增加可选持续强度倍率 `float HazardIntensityScale { get; set; } = 1.0f;`（默认 1.0 不破坏已有模块兼容）。
- 当 `T=0` 灾前未完破 `3/3` 时，根据已攻克步骤与实际进度计算真实减灾率：
  - 攻克 `1/3` 步：初始灾场与持续扩散强度倍率下调 **~22%**；
  - 攻克 `2/3` 步：下调 **~45%**；
  - 若已有部分推进但未满整步，按比例给予温和减免（上限仍保留至少 45% 原始灾害强度，确保漏防仍具毁灭压迫感）。
- 同步接入 `ProceduralDisasterModule` 与经典灾难模块（火焰蔓延概率、毒雾/异变场增长率、感染率/生成间隔），让前期未完破的努力产生肉眼可见的长期回报。

### 5. 为 AI 补齐 3 项高价值感知上下文（不改静态 System Prompt）

全部注入 `user` JSON（严守紧凑字符预算）：

1. **`me.planStatus`（在途执行状态）**：
   - 如 `"正驾驶越野SUV前往西区医院(余55m)，约4s抵达"` / `"已抵达目标同伴林国强身旁(距8m)，可面对面交流"` / `"正在步行前往停机坪(余140m)"`，大幅降低 AI 半路频繁改道来回掉头的蠢动作。
2. **`spatial.nearbyCars`（36m 内可用车辆）**：
   - 最多列出 3 辆静止空车或同向有空座且由成年人驾驶的车辆（如 `商务疏散中巴(0/9座·距18m)`、`医疗救护车(1/4座·距24m)`），让成年 AI 自主决策“开 9 座中巴接同伴/救人”。
3. **`pinnedFacts`（关键事实防遗忘条）**：
   - 最多 3 条紧凑置顶事实：① 当前未解危机阶段的公开障碍；② 全城核心对症装备持有人与坐标；③ 最近一次重要异常目击或停机坪开放状态。彻底避免关键线索被日常闲聊冲出 `Memories` 窗口。

---

## 四、 第二期：「暗流」隐藏破坏者（内奸）模式

### 1. 模式定位与入口开关

在左侧「灾难与社区参数」卡片增加下拉项 **`🕵️ 暗流破坏者`**：
- `关闭（纯净协作演化）`
- `随机 1~2 名（默认推荐）`
- `固定 2 名（高悬疑对抗）`

附加观察者选项（默认关闭保持悬疑感）：
- **`👁️ 观察者透视身份`**：默认不在 3D 头顶与市民面板剧透内奸身份，仅在终局「真相大白」面板完整揭示真凶、动机、每次破坏与暴露经过；观察者可随时手动开启上帝视角查看内奸暗线。

### 2. 数据结构与隐藏动机模型

建议在 `Core.Simulation/Agents/` 新增 `SaboteurModels.cs`（枚举与数据结构均为英文标识符）：

```csharp
public enum SaboteurMotive : byte
{
    None = 0,
    DoomsdayAcceleration = 1, // 末日加速派：执念或受雇让灾难按期爆发，阻挠破局
    SelfishMonopoly = 2,      // 自私独占派：不信集体能破局，暗中抢工具/锁停机坪/囤空物资独活
    ParanoidDenier = 3        // 偏执否认派：坚信警报是阴谋，试图拆除“制造恐慌的装置”
}

public enum SabotageKind : byte
{
    None = 0,
    PoisonClue = 1,        // 投放看似合理却误导方向的假线索
    SabotageProgress = 2,  // 暗中使绊子，使某危机阶段进度倒退 12%~18%
    DamageTool = 3,        // 靠近持装备专家 18m 内破坏/大幅削弱其核心装备耐久
    SabotageHelipad = 4,   // 在停机坪偷放燃油或破坏检修状态
    IgniteDistraction = 5  // 灾前提前点燃局部火点/制造骚乱引开专家
}

public sealed record SabotageEventRecord(
    float SimHour,
    int ActorId,
    string ActorName,
    SabotageKind Kind,
    string TargetSummary,
    string PublicTraceNote,
    bool Witnessed,
    int WitnessCount);

public sealed record AccusationRecord(
    float SimHour,
    int AccuserId,
    int TargetId,
    string Reason,
    int SupportVotes,
    bool Expelled,
    bool TargetWasRealSaboteur);
```

在 `NPCAgent` 上新增轻量状态字段：
- `SaboteurMotive HiddenMotive { get; set; } = SaboteurMotive.None;`（`!= None` 即为隐藏内奸）
- `bool IsExposedOrExpelled { get; set; }`（被群体公决驱逐后：逐出 KOL 阵营、禁入防空洞与停机坪、交出公用工具）
- `int SuspicionScore { get; set; }`（来自公开指控与附议累积，非真实身份泄露）
- `int SabotageActionsExecuted { get; set; }`、`int SabotageActionsWitnessed { get; set; }`
- `HashSet<int> AccusedByNpcIds { get; }`
- `float LastSabotageSimHour { get; set; } = -99f;`（防止连续每轮无限刷破坏，保持合理物理行动间隔，如 `>= 1.2h`）

**身份隔离铁律**：
- 绝不在 `publicClues`、`coLocatedPeers`、`activeKols` 或任何他人可见的 Prompt 字段里输出 `HiddenMotive`；
- 仅在**本人请求**时向其 `user` JSON 写入 `secretAgenda`（动机说明、当前隐蔽风险提示与可选 `sabotageAction` 字段描述）。

### 3. 五种真实物理破坏手段（`sabotageAction`）

| 动作 (`type`) | 物理前置条件 | 客观世界后果 | 留下的破绽与目击规则 |
| :--- | :--- | :--- | :--- |
| **`poison_clue`**<br>投放假线索 | 灾前窗口、持有至少 1 条线索或与人交谈过 | 往公共线索池写入 1 条与真实机制相悖的伪科学线索（标记内部 `IsPoisonedBySaboteur = true` 供终局揭示） | 若后续有人拿着该线索提交并受挫，裁判可反馈“参数与实测矛盾”；若有 `22m` 内同伴，可能目击其私下散播未核实消息 |
| **`sabotage_progress`**<br>暗毁阶段进度 | 灾前窗口、该危机阶段 `ProgressPercent >= 25%` 且行动者接近至少 1 位贡献者或已混入阵营 | 目标阶段进度真实倒退 **`12%–18%`**（不低于 `0%`），并触发全城异常警报（*“第 2 步数据遭人为篡改，进度倒退 15%！”*） | `22m` 内有其他存活 NPC 时，按距离生成模糊目击记忆（例：`“见汽修工刚才在仪器旁徘徊，随即读数骤降”`）；无人在场则暂时无人察觉 |
| **`damage_tool`**<br>暗毁/偷损装备 | 目标持有完好 `EquippedTool` 且距离 **`<= 18m`** | 目标工具耐久骤降 `0.45–0.85`（归零则损坏报废）；自私独占派可优先偷走而非砸毁 | 被害者立刻感知工具损毁；`20m` 内第三者有概率目击嫌疑人接近过被害者 |
| **`sabotage_helipad`**<br>破坏停机坪 | 行动者位于停机坪 **`<= 24m`** 内且直升机尚未起飞/报废 | 燃油减少 `20%–30%` 或将 `IsInspected` 重置为 `false`（被迫重新检修） | 停机坪附近 `28m` 内有人则留下明确目击；无人时全城只收到“油量异常骤降，疑似人为渗漏”预警 |
| **`ignite_distraction`**<br>制造混乱火点 | 行动者身处城区或郊区非安全区（可直接联动现有风向火场） | 在当前坐标附近点燃真实着火点 `WorldGridState.IgniteSpot` 并产生短时警报，逼迫周边专家中断解谜避险或灭火 | 消防/警员及 `24m` 内目击者收到“有人在起火点附近异常活动”记忆 |

**可选的人性反转**：因为 100% 由内奸 AI 自己决定，如果灾难比他预期更残酷、或者同伴真诚救了他一命（`TimesRescued > 0`），他的大模型完全可以**自主选择不再搞破坏、甚至反过来帮忙救人破局**！

### 4. 好人 AI 反制：零天眼推理 + 公开质询与驱逐（`accuseNpcId`）

为了让“抓内奸”成为真正由 AI 涌现的群像戏：

1. **物理异常事件广而告之**：只要发生进度倒退、工具暗毁、油量骤降或伪证矛盾，全城动态广场与 `pinnedFacts` 会发布**客观事件结果**（不包含真凶 ID），只提示*“疑似存在人为破坏，请结合现场目击与近期言行交叉核对”*。
2. **模糊目击证词机制**：
   - 若破坏发生时身边无他人 → **完美隐身**（`Witnessed = false`）；
   - 若 `22m` 内仅 1–2 人且处于混乱期 → 生成**高不确定度证词**（有时只看清职业/方位，不直报姓名，保留误判空间）；
   - 若近距离 `<= 10m` 贴脸作案或被连续目击 2 次 → 证词直指姓名与具体行为。
3. **公开质询与附议驱逐**：
   - 好人 AI 可选输出 `accuseNpcId` + `accuseReason`（不超过 24 字）；
   - 广场实时显示：`⚠️ 质询：医生叶雪 质疑 汽修工张伟：「刚看到你独处停机坪油泵旁，油量立刻掉了25%！」`
   - 当对某人的指控获得 **正式 KOL 拍板支持（且追随者 ≥ 2）** 或 **≥ 3 位不同存活市民公开附议（`accuseNpcId` 指向同一人）** 时，执行社区公决驱逐：
     - 目标 `IsExposedOrExpelled = true`；
     - 自动踢出 KOL 阵营（若是 KOL 则卸任失势）、逐出当前自建地堡、禁止登机停机坪、没收其自制工具交还团队公用；
     - **允许误判冤枉好人！** 若被驱逐的是清白的关键专家（`HiddenMotive == None`），其工具与进度贡献丢失，会真实拖累全城破局，把人性猜忌的代价完整展现出来。
4. **公决防刷护栏**：每人对同一目标仅计 1 票；每人每 `2h` 内最多发起 1 次指控，避免广场刷屏乱咬。

### 5. UI 展现与终局「真相大白」

- **左侧设定栏**：新增 `🕵️ 暗流破坏者` 下拉框 + 折叠小开关 `透视身份（剧透）`。
- **3D 地图与市民面板**：默认不暴露内奸标识；仅当某人被公开质询/驱逐时显示警告标记（如 `⚠ 被质询` / `🚫 已驱逐`）；若观察者主动打开透视开关，则在面板与头顶显示隐藏暗红标识。
- **终局结算面板**：新增 **「🕵️ 暗流真相揭晓」** 区块：
  - 逐一列出本局所有隐藏破坏者（姓名、职业、隐藏动机、累计破坏次数、是否被成功抓获/驱逐、最终结局是逃上直升机/幸存/覆灭）；
  - 列出本局**误判冤枉记录**（如有好人被冤枉驱逐）；
  - 列出按时间排序的关键破坏与目击破绽事件链（`SabotageEventRecord` + `AccusationRecord`）。
- **跨世代传承衔接**：若一名未暴露的内奸最终活下来或成功乘直升机逃离，可将其作为普通老兵进入下一世（不继承内奸身份，或仅保留其偏执求生性格特质）；若内奸在绝境中选择 `legacyAction` 留痕，其遗言甚至可以是**忏悔真相或临终嘲讽**！

---

## 五、 线上 vs 本地速率公平性如何与内奸模式协同

| 维度 | 线上云端 API（`~1.2s/次`） | 本地 35B 大模型（`~16–20s/次`） |
| :--- | :--- | :--- |
| 灾前 `T-28h → T-0h` 主思考总预算 | `populationCount × 8` 次 | `populationCount × 8` 次（**严格相等**） |
| 裁判判卷耗时扣除倒计时 | `0h` | `0h`（**零惩罚**） |
| 内奸行动与好人反制回合比例 | 随思考轮询严格等比 | 随思考轮询严格等比（**正反博弈公平**） |
| 灾爆后（`T <= 0`） | 真实物理时间驱动 | 真实物理时间驱动 |
| `StaticSingleStreamingSystemPrompt` | 字节级不变 | 字节级不变（**KV 前缀缓存 100% 保留**） |

---

## 六、 分期改动文件清单与单元测试计划

### 第一期：物理平衡与 AI 智能升级
- **涉及文件**：
  - [LlmRuntimeOptionResolver.cs](file:///e:/work/sanbox/DisasterSandbox/Core.LLMBridge/LlmRuntimeOptionResolver.cs) & [LLMScheduler.cs](file:///e:/work/sanbox/DisasterSandbox/Core.LLMBridge/LLMScheduler.cs)：认知配额双轨时钟、判卷 0 扣时、最低机动窗口；
  - [EvacuationHubModels.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/World/EvacuationHubModels.cs)：拆分检修资格与登机限制、储油泵加油、`T-6.5h` 动态预警、`T=0` 灾爆全面放开抢座；
  - [IDisasterModule.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/Disasters/IDisasterModule.cs) 及各灾难模块：增加 `HazardIntensityScale` 持续减灾倍率；
  - [SimulationEngine.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/SimulationEngine.cs)：有限库存超市发粮（`SupermarketStockDays`）、`T-6h` 可选局部前兆险情；
  - [DualTrackLLMClient.cs](file:///e:/work/sanbox/DisasterSandbox/Core.LLMBridge/DualTrackLLMClient.cs) & [LLMScheduler.cs](file:///e:/work/sanbox/DisasterSandbox/Core.LLMBridge/LLMScheduler.cs)：`planStatus`、`nearbyCars`、`pinnedFacts`（全走 `user` 载荷）；
  - [SurvivalReportGenerator.cs](file:///e:/work/sanbox/DisasterSandbox/Core.Simulation/Analytics/SurvivalReportGenerator.cs) & [MainSandboxController.cs](file:///e:/work/sanbox/DisasterSandbox/Engine.Presentation/Scripts/MainSandboxController.cs)：公平性统计字段与 HUD 思考配额展示。
- **必补单元测试**：
  1. 24 人 / 50 人线上与本地模拟相同思考次数时，灾前剩余倒计时完全一致；判卷 0 扣时；灾爆后切回物理时间。
  2. 停机坪：机动专家可检修且不扣个人口粮；`T-6.5h` 低进度提前开放；`T=0` 灾爆后原受限关键人物可正常抢座登机。
  3. 超市：按人口初始化有限总库存，多人囤粮真实扣除，归零后不再凭空发粮并触发广播。
  4. 阶梯减灾：攻克 `1/3` 与 `2/3` 步后，灾爆持续扩散强度倍率确实下调且不再几秒弹回 100%。
  5. `StaticSingleStreamingSystemPrompt` 字节级回归校验继续通过。

### 第二期：「暗流」破坏者（内奸）模式
- **涉及文件**：
  - 新增 `Core.Simulation/Agents/SaboteurModels.cs`；
  - `Core.Simulation/Agents/AgentModels.cs`、`Core.Simulation/SimulationEngine.cs`：内奸抽取、5 种物理破坏动作、22m 目击、公开质询与群体驱逐；
  - `Core.LLMBridge/DualTrackLLMClient.cs`、`Core.LLMBridge/LLMScheduler.cs`：解析 `sabotageAction` / `accuseNpcId`、严格隔离 `secretAgenda`（绝不泄漏给他人 Prompt 或静态 System Prompt）；
  - `Core.Simulation/Analytics/SurvivalReportGenerator.cs` & `Engine.Presentation/Scripts/MainSandboxController.cs`：模式下拉开关、可选剧透开关、广场质询播报、终局「暗流真相揭晓」区块。
- **必补单元测试**：
  1. 身份隔离校验：普通市民与观察者默认 `user` Prompt 绝不包含任何他人的 `HiddenMotive` 或 `secretAgenda`。
  2. 5 种物理破坏前置条件与后果（假线索可入池且标记伪证、进度真实倒退 12%~18%、距离超限不可毁工具、停机坪放油/撤检、灾前真实点燃火点）。
  3. 目击规则：无人区完美隐身（`Witnessed=false`），`22m` 内产生异常目击记忆。
  4. 公决驱逐：单人指控不可驱逐，KOL 或 ≥3 人附议后真实驱逐并禁入地堡/停机坪；误冤枉好人同样生效且写入终局报告。
  5. `StaticSingleStreamingSystemPrompt` 字节级静态不变回归校验。

---

## 七、 已拍板配置与第二期开发备忘

1. **实施节奏**：先只落地第一期并实机验收，稳了再开第二期。
2. **「暗流破坏者」默认值**：第二期默认设为**关闭**（手动开启），下拉提供 `关闭 / 随机 1~2 名 / 固定 2 名`。
3. **自适应灾前思考配额**：24 人局 **`K = 5`（120 次）**，50 人局 **`K = 3`（150 次）**，中间人口线性平滑插值。
4. **第二期提前备忘**：
   - 将极简 `sabotageAction` / `accuseNpcId` 声明一次性静态写入 `StaticSingleStreamingSystemPrompt`，由引擎严格拦截非内奸误填；
   - `secretAgenda` 严格隔离真实 `reason` 与伪装 `speech`；
   - `poison_clue` 支持被识破后标注 `[已证伪]`；
   - KOL 驱逐折算 **2 票**，仍需至少 **1 名同伴附议**凑满 **3 票**；驱逐生效时同步物理清出机舱与掩体；
   - `ParanoidDenier` 在灾爆目睹实灾后触发认知崩塌，自动停止破坏。
