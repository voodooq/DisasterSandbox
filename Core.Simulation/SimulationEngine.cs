using System.Diagnostics;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.Spatial;
using Core.Simulation.Traffic;
using Core.Simulation.UtilityAI;
using Core.Simulation.World;

namespace Core.Simulation;

/// <summary>
/// 沙盒单局终局状态：进行中 / 灾难一方获胜（全员覆灭）/ 人类幸存 / 齐心协力灾前成功化解危机！
/// </summary>
public enum SimulationEndState
{
    Running = 0,
    DisasterVictory = 1,
    SurvivorsVictory = 2,
    DisasterAvertedVictory = 3
}

public sealed class SimulationEngine
{
    /// <summary>
    /// 默认游戏时间流逝比率：1 模拟小时 = 15 真实物理秒（使真实 m/s 步行与车速完美契合 24h 倒计时）
    /// </summary>
    public const float DefaultSimHoursPerSec = 1f / 15f;
    /// <summary>
    /// 纯 AI 单人真流式模式下的推荐基础时钟流速（32 现实秒 = 1 模拟小时，28h 灾前约 15 分钟），
    /// 让本地 35B 单并发流式在灾前有充裕算力轮询全城 50 位独立灵魂，避免“算力剥夺”导致的未觉醒停滞。
    /// </summary>
    public const float PureAiSimHoursPerSec = 1f / 32f;

    public WorldScaleConfig Config { get; }
    public CityLayout Layout { get; }
    public NavigationGrid NavGrid { get; }
    public WorldGridState Grid { get; }
    public RoadGraph Roads { get; }
    public KolSystem Kols { get; }
    public List<NPCAgent> Agents { get; }
    public List<AppearanceGene> AppearanceGenes { get; }
    public List<VehicleAgent> Vehicles { get; }
    public List<IDisasterModule> Disasters { get; } = new();

    public float RemainingCountdownHours { get; private set; }
    public float ElapsedSimHours { get; private set; }
    public float SocialChaosLevel { get; private set; }
    public int AliveCount { get; private set; }
    public SimulationEndState EndState { get; private set; } = SimulationEndState.Running;
    public bool IsCompleted => EndState != SimulationEndState.Running;

    /// <summary>
    /// 纯观察者上帝战报库（DisasterArchiveLibrary.json）：仅用于玩家 UI 复盘面板，彻底切断 NPC 世界内读取通道！
    /// </summary>
    public DisasterArchiveLibrary? ArchiveLibrary { get; set; }
    /// <summary>
    /// 世界内跨世代物理遗物仓库（CivilizationRelicBank.json）：城市资料馆仅读取其中 IsCatalogedInArchive == true 的真实传世记录
    /// </summary>
    public CivilizationRelicBank? RelicBank { get; set; }
    /// <summary>
    /// 本世代地图上存世的物理遗物（含前世遗留未入库废墟遗物 + 本世新创建遗物，供考古发掘与 3D 信标呈现）
    /// </summary>
    public List<CivilizationRelic> ActiveWorldRelics { get; } = new(24);
    /// <summary>
    /// 本世代由 NPC 自主新创建的物理留痕列表（终局参与物理抗毁与熵增结算）
    /// </summary>
    public List<CivilizationRelic> CurrentRunCreatedRelics { get; } = new(16);
    public RelicSettlementSummary? LastRelicSettlement { get; private set; }
    private float _relicStepTimerSec;
    /// <summary>
    /// 可选挂载的跨轮次「幸存者代际传承仓库」，用于老兵保留记忆复生、新人补满人口与多轮存活趋势分析
    /// </summary>
    public SurvivorLineageStore? LineageStore { get; }
    public int GenerationNumber { get; }
    public int StartingVeteranCount { get; private set; }
    public int StartingNewcomerCount { get; private set; }
    public GenerationRunMetric? LastGenerationMetric { get; private set; }

    /// <summary>
    /// 本局动态随机生成的隐藏灾前化解危机方案（局中保密，待 AI 交流摸索或终局揭晓）
    /// </summary>
    public CrisisSolutionPlan? CrisisPlan { get; private set; }
    public List<ArchiveTimelineStep> TimelineLog { get; } = new(48);
    public ArchiveSaveOutcome? LastArchiveOutcome { get; private set; }
    public int ArchiveStudiesThisRun { get; private set; }
    public int KnowledgeTeachingsThisRun { get; private set; }
    public int MutualAidSavesThisRun { get; private set; }
    public int DistressCallsThisRun { get; private set; }
    /// <summary>
    /// 全城由 NPC 消耗物资与工具自发建造的物理防空洞 / 抗毒隔离舱 / 防火堡垒列表
    /// </summary>
    public List<BuiltShelter> BuiltShelters { get; } = new(16);
    /// <summary>
    /// 城郊固定应急停机坪与 8 座应急直升机（每局 1 架次，唯一可彻底脱离受灾城市的特殊载具枢纽）
    /// </summary>
    public EvacuationHelipad Helipad { get; }
    public int EscapedRegionCount { get; private set; }
    public const int MaxBuiltShelters = 12;
    public const float RegionalEscapeMinFoodDays = 1.2f;
    /// <summary>
    /// 供表现层底部互动广场实时消费的事件队列（含 NPC 死因、争斗、抢粮、结盟、站队与造物）
    /// </summary>
    public Queue<WorldFeedEvent> PendingUiFeedEvents { get; } = new();
    /// <summary>
    /// 全城最近关键动态滚动缓存（最新在前，供 AI 决策感知他人死因与争斗，严格硬上限 16 条）
    /// </summary>
    public List<WorldFeedEvent> RecentWorldEvents { get; } = new(16);

    private bool _loggedFirstSafeArrival;
    private readonly bool[] _wasAlive;
    private float _lootConflictTimerSec;
    private float _faceToFaceTimerSec;
    private float _lastClueFeedSimHour = -99f;
    private int _clueFeedBroadcastCount;
    private float _lastTeachFeedSimHour = -99f;
    private int _teachFeedBroadcastCount;
    private readonly List<(string Text, int Count)> _faceTeachMemeCounts = new(8);
    private float _afflictionTimerSec;

    private readonly Random _rng;
    private readonly SpatialHashGrid _spatial;
    private readonly FlowField _evacFlowField;
    private readonly List<NPCAgent> _neighborBuf = new(64);
    private readonly List<int> _aliveZombieIndices = new(64);
    private readonly List<int>[] _edgeVehicles;
    private readonly Stopwatch _tickSw = new();
    private double _totalTickMs;
    private long _tickCount;
    private int _aiSliceCursor;
    private float _flowFieldTimerSec;
    private float _roadRouteTimerSec;
    private int _lastFireCellCount;

    public SimulationEngine(WorldScaleConfig config, params IDisasterModule[] disasters)
        : this(config, lineageStore: null, disasters)
    {
    }

    public SimulationEngine(WorldScaleConfig config, SurvivorLineageStore? lineageStore, params IDisasterModule[] disasters)
    {
        Config = config;
        LineageStore = lineageStore;
        GenerationNumber = lineageStore?.NextGenerationNumber ?? 1;
        _rng = new Random(config.Seed);
        Layout = CityLayout.Build(config);
        Roads = Layout.Roads;
        Helipad = new EvacuationHelipad
        {
            X = Layout.HelipadPoint.X,
            Z = Layout.HelipadPoint.Z,
            BaseY = Layout.HelipadBaseY,
            Capacity = EvacuationHelipad.DefaultCapacity,
            FuelPercent = EvacuationHelipad.DefaultInitialFuelPercent,
            WarmupRequiredHours = EvacuationHelipad.DefaultWarmupHours
        };
        NavGrid = new NavigationGrid(Layout, config.NavigationResolution);
        Grid = new WorldGridState(config, _rng);
        _spatial = new SpatialHashGrid(config.SpatialBucketSize);

        _evacFlowField = new FlowField(NavGrid.Resolution, config.MapSizeMeters);
        _evacFlowField.BakeToGoals(Layout.SafeZoneCamps, NavGrid, hazardGrid: null);

        _edgeVehicles = new List<int>[Roads.Edges.Count];
        for (int i = 0; i < _edgeVehicles.Length; i++)
            _edgeVehicles[i] = new List<int>(8);

        RemainingCountdownHours = config.CountdownHours;

        Disasters.AddRange(disasters);
        Kols = new KolSystem(config);
        Agents = SpawnAgents(config, lineageStore?.GetActiveVeteransSnapshot());
        _wasAlive = new bool[Agents.Count];
        for (int i = 0; i < _wasAlive.Length; i++) _wasAlive[i] = Agents[i].IsAlive;
        AliveCount = Agents.Count;
        AppearanceGenes = GenerateAppearanceGenes(config.Seed, Agents);
        Vehicles = SpawnVehicles(config);

        // 仅在非纯 AI 模式下开局预置种子 KOL；纯 AI 模式下 0 个硬塞 KOL，完全由 50 位独立灵魂自主决定谁崛起！
        if (!config.PureAiMode)
            SeedInitialKols();

        string lineageNote = StartingVeteranCount > 0
            ? $"第{GenerationNumber}轮({StartingVeteranCount}老兵+{StartingNewcomerCount}新人)"
            : $"第{GenerationNumber}轮(全员{Agents.Count}新人)";
        RecordTimelineStep("开局", $"{lineageNote}：{GetDisasterSummary()}（种子#{config.Seed}）");
    }

    public string GetDisasterSummary() =>
        Disasters.Count > 0 ? string.Join(" + ", Disasters.Select(d => d.Name)) : "未知灾难";

    public string GetDisasterCoverageSummary() =>
        Disasters.Count > 0 ? string.Join(" | ", Disasters.Select(d => d.CoverageSummary)) : "未知范围";

    public string GetDisasterMechanismBrief() =>
        Disasters.Count > 0 ? string.Join("；", Disasters.Select(d => d.MechanicBrief)) : "未知灾难机制";

    /// <summary>
    /// 在灾前尚未爆发阶段热替换本局动态随机/AI原创灾难组合（不中断已运行的 3D 场景与 NPC 状态）
    /// </summary>
    public bool InstallDynamicDisasters(IEnumerable<IDisasterModule> modules)
    {
        if (IsCompleted || RemainingCountdownHours <= 0f) return false;
        var list = modules?.Where(m => m != null).ToList();
        if (list == null || list.Count == 0) return false;

        Disasters.Clear();
        Disasters.AddRange(list);

        // 同步主异变视觉雾色（取首个 ProceduralDisasterModule 的主题色）
        foreach (var d in Disasters)
        {
            if (d is ProceduralDisasterModule pdm)
            {
                Grid.AnomalyColorR = Math.Clamp(pdm.Profile.ColorR, 0.08f, 1.0f);
                Grid.AnomalyColorG = Math.Clamp(pdm.Profile.ColorG, 0.08f, 1.0f);
                Grid.AnomalyColorB = Math.Clamp(pdm.Profile.ColorB, 0.08f, 1.0f);
                break;
            }
        }

        string title = GetDisasterSummary();
        string cov = GetDisasterCoverageSummary();
        // 同步刷新 SimHour 0 开局节点中的灾名，避免出现“0h 报默认假灾名 → 1h 又换原创灾名”的前后错乱
        if (TimelineLog.Count > 0 && TimelineLog[0].Category == "开局")
        {
            string lineageNote = StartingVeteranCount > 0
                ? $"第{GenerationNumber}轮({StartingVeteranCount}老兵+{StartingNewcomerCount}新人)"
                : $"第{GenerationNumber}轮(全员{Agents.Count}新人)";
            TimelineLog[0].Summary = $"{lineageNote}：{title}（种子#{Config.Seed}）";
        }
        RecordTimelineStep("灾变确立", $"本局灾变：{title}（覆盖：{cov}）");
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Info,
            $"🌍 本局动态灾变已生成：【{title}】({cov})",
            0f, 0f));
        return true;
    }

    /// <summary>
    /// 推送一条全城实时事件：同步进入底部互动广场展示，并进入 RecentWorldEvents 供其他 AI 大脑感知趋利避害
    /// </summary>
    public void PushWorldFeedEvent(WorldFeedKind kind, string stickerId, string text, int primaryNpcId, float x, float z)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var evt = new WorldFeedEvent(kind, stickerId, text.Trim(), primaryNpcId, x, z, ElapsedSimHours);

        RecentWorldEvents.Insert(0, evt);
        if (RecentWorldEvents.Count > 16)
            RecentWorldEvents.RemoveAt(RecentWorldEvents.Count - 1);

        PendingUiFeedEvents.Enqueue(evt);
        while (PendingUiFeedEvents.Count > 48)
            PendingUiFeedEvents.Dequeue();
    }

    /// <summary>
    /// 记录本局演化流程关键时间轴节点（终局高存活时自动沉淀至城市抗灾资料馆供后续 AI 学习）
    /// </summary>
    public void RecordTimelineStep(string category, string summary)
    {
        if (string.IsNullOrWhiteSpace(summary) || TimelineLog.Count >= 48) return;
        TimelineLog.Add(new ArchiveTimelineStep
        {
            SimHour = ElapsedSimHours,
            RemainingCountdownHours = RemainingCountdownHours,
            Category = category,
            Summary = summary.Trim()
        });
    }

    /// <summary>
    /// 纯 AI 模式核心执行入口：完全按该 NPC 自己的大模型亲自做出的动作、自由路线规划与目的地意图执行
    /// </summary>
    public void ApplyAiActionDecision(NPCAgent npc, ActionType chosenAction, string? targetIntent, AutonomousMovePlan? movePlan = null)
    {
        if (!npc.IsAlive || chosenAction == ActionType.Dead) return;

        npc.AiDecisionCount++;
        if (!string.IsNullOrWhiteSpace(targetIntent))
            npc.AiTargetIntent = targetIntent.Trim().ToLowerInvariant();
        if (movePlan != null && movePlan.Mode != MoveMode.None)
        {
            float half = Config.MapSizeMeters * 0.46f;
            npc.MovePlan = new AutonomousMovePlan
            {
                Mode = movePlan.Mode,
                TargetNpcId = movePlan.TargetNpcId,
                TargetX = movePlan.TargetX.HasValue ? Math.Clamp(movePlan.TargetX.Value, -half, half) : null,
                TargetZ = movePlan.TargetZ.HasValue ? Math.Clamp(movePlan.TargetZ.Value, -half, half) : null,
                Landmark = movePlan.Landmark ?? string.Empty,
                Style = movePlan.Style,
                Reason = movePlan.Reason ?? string.Empty
            };
        }

        bool changed = npc.CurrentAction != chosenAction;
        npc.CurrentAction = chosenAction;
        npc.ActionLockTimer = 999f; // 保持 AI 的决定直到该灵魂下一次独立思考

        if (changed || !string.IsNullOrWhiteSpace(targetIntent) || movePlan != null)
            OnNpcActionChanged(npc);
    }

    /// <summary>
    /// 挂载本局由本地大模型（或随机兜底）动态生成的隐藏危机化解蓝图，并将初始碎片线索秘密分发给不同职业的 NPC
    /// </summary>
    public void InstallCrisisPlan(CrisisSolutionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        CrisisPlan = plan;

        var usedNpcIds = new HashSet<int>();
        for (int c = 0; c < plan.InitialClues.Count; c++)
        {
            var clue = plan.InitialClues[c];
            if (string.IsNullOrWhiteSpace(clue.ClueText)) continue;

            // 优先将碎片线索秘密分给对应职业的存活 NPC；若未命中则随机选一位不重复的存活市民
            NPCAgent? holder = null;
            if (!string.IsNullOrWhiteSpace(clue.PreferredOccupationKeyword))
            {
                for (int i = 0; i < Agents.Count; i++)
                {
                    var a = Agents[i];
                    if (!a.IsAlive || usedNpcIds.Contains(a.Id)) continue;
                    if (a.Occupation.Contains(clue.PreferredOccupationKeyword, StringComparison.Ordinal))
                    {
                        holder = a;
                        break;
                    }
                }
            }
            if (holder == null)
            {
                for (int tries = 0; tries < 20; tries++)
                {
                    var cand = Agents[_rng.Next(Agents.Count)];
                    if (cand.IsAlive && !usedNpcIds.Contains(cand.Id))
                    {
                        holder = cand;
                        break;
                    }
                }
            }
            if (holder == null) continue;

            usedNpcIds.Add(holder.Id);
            if (!holder.KnownClues.Contains(clue.ClueText))
                holder.KnownClues.Add(clue.ClueText);
            holder.PushMemory(ElapsedSimHours, $"[私下异常线索] {clue.ClueText}", 0.90f);
        }
    }

    /// <summary>
    /// 应用某位 NPC 自主尝试化解当前危机难题的裁决结果；仅在灾前窗口（RemainingCountdownHours > 0）生效，支持开放匹配可并行步骤！
    /// </summary>
    public bool ApplyCrisisAttemptEvaluation(
        NPCAgent actor,
        string approach,
        CrisisEvaluationResult eval)
    {
        // 灾爆后彻底关闭灾前危机裁决，防止灾后纯求生动作再被判为灾前受挫
        if (CrisisPlan == null || IsCompleted || !actor.IsAlive || RemainingCountdownHours <= 0f) return false;

        var evaluable = CrisisPlan.GetEvaluableSteps();
        CrisisStep? step = null;
        if (eval.MatchedStepIndex is int mIdx)
        {
            for (int i = 0; i < evaluable.Count; i++)
            {
                if (evaluable[i].StepIndex == mIdx && !evaluable[i].IsSolved)
                {
                    step = evaluable[i];
                    break;
                }
            }
        }
        step ??= CrisisPlan.GetCurrentActiveStep();
        if (step == null) return false;

        int rawDelta = Math.Clamp(eval.ProgressDelta, 0, 100);
        if (eval.StepCompleted && rawDelta < 60) rawDelta = 100;

        // 物理执行摩擦 1：单次推进上限（Ⅰ~Ⅳ级 35%/30%/25%/22%）、硬核物理验证冷却（2.2h~4.0h 期间零蚂蚁搬家）与禁止同一人连刷自嗨！
        int singleCap = Math.Clamp(CrisisPlan.DifficultySpec.SingleAttemptProgressCap, 20, 40);
        int delta = (eval.Advanced || eval.StepCompleted || rawDelta > 0)
            ? Math.Min(Math.Max(rawDelta, eval.StepCompleted ? singleCap : 0), singleCap)
            : 0;

        float cooldownHours = MathF.Max(1.0f, CrisisPlan.DifficultySpec.StepCooldownHours);
        string frictionNote = string.Empty;
        if (delta > 0 && step.ProgressPercent > 0)
        {
            bool samePersonRepeat = step.LastContributorNpcId == actor.Id && (ElapsedSimHours - step.LastProgressSimHour < 3.5f);
            bool verificationCooling = (ElapsedSimHours - step.LastProgressSimHour) < cooldownHours;
            if (samePersonRepeat)
            {
                delta = 0;
                frictionNote = "（需换其他同伴交叉验证/协作接力，同一人短时间内不可连续刷满进度）";
            }
            else if (verificationCooling)
            {
                // 硬冷却防蚂蚁搬家：现场核验/实验未落地前不再白送 +8%（防止 7 人在 0.8h 内口头轮番堆满进度条）
                float remCool = MathF.Max(0.1f, cooldownHours - (ElapsedSimHours - step.LastProgressSimHour));
                delta = 0;
                frictionNote = $"（现场核验尚在进行，还需约{remCool:F1}h落地后方可进入下一阶段推进）";
            }
        }

        // 物理执行摩擦 1A：若裁判评语明确指出“缺乏/尚缺/未能/未涉及”等关键短板，50% 以上已进入实体落地期，不可靠重复半成品设想硬堆满 100%！
        if (delta > 0 && step.ProgressPercent >= 50 && HasCriticalMissingGap(eval.Feedback))
        {
            delta = 0;
            frictionNote = "（方向已明但方案仍缺核心条件/实体措施，50%以上须补齐所缺环节方可继续推进）";
        }

        bool isFinalExecStep = CrisisPlan.Steps.Count > 0 && step.StepIndex == CrisisPlan.Steps[^1].StepIndex;
        bool completedNow = false;
        bool startedDeploymentNow = false;

        if (delta > 0)
        {
            int projectedProgress = Math.Min(100, step.ProgressPercent + delta);

            // 物理执行摩擦 1B：检查实体工具与「需 KOL 统一领导」硬门槛（外交步 / 最终全城同步执行步绝不能靠散兵游勇单打独斗完成！）
            int cityActiveTools = 0;
            for (int i = 0; i < Agents.Count; i++)
                if (Agents[i].IsAlive && Agents[i].EquippedTool != null)
                    cityActiveTools++;

            int qualifiedKolCount = CrisisSolutionPlan.CountQualifiedKols(Agents);
            bool requiresKolLead = CrisisPlan.RequiresKolLeadership(step);
            bool actorHasKolTeam = CrisisSolutionPlan.HasQualifiedKolBacking(actor, Agents);

            bool needsKolLeadership = requiresKolLead
                && projectedProgress > 50
                && (qualifiedKolCount == 0 || !actorHasKolTeam);
            bool needsPhysicalTool = (step.RequiresToolOrResearch || isFinalExecStep)
                && projectedProgress > 60
                && actor.EquippedTool == null
                && cityActiveTools == 0;

            // 物理执行摩擦 1C：标明需要多人协作的步骤，单靠 1 位市民无法独自收口（须至少 2 位不同市民参与接力验证方可越过 75% 突破线）
            bool wouldNeedSecondPartner = step.RequiresCollaboration
                && projectedProgress > 75
                && !step.ContributorNpcIds.Any(cid => cid != actor.Id);

            if (needsKolLeadership)
            {
                projectedProgress = Math.Max(step.ProgressPercent, 50);
                delta = projectedProgress - step.ProgressPercent;
                frictionNote = qualifiedKolCount == 0
                    ? "（该阶段须由正式KOL率领至少2名追随者统一指挥完成，当前全城尚无达标KOL，最高止步50%）"
                    : "（该阶段须由达标KOL或其阵营成员统一协同完成，单打独斗无法独立突破50%）";
            }
            else if (needsPhysicalTool)
            {
                projectedProgress = Math.Max(step.ProgressPercent, 60);
                delta = projectedProgress - step.ProgressPercent;
                frictionNote = "（理论方向已明但全城尚无实体自制工具/阻断装备支撑，最高止步60%，需先动手造物）";
            }
            else if (wouldNeedSecondPartner)
            {
                projectedProgress = Math.Max(step.ProgressPercent, 75);
                delta = projectedProgress - step.ProgressPercent;
                frictionNote = "（该步需至少2位同伴协作接力验证，当前已推进至75%，待另一位同伴协同收口）";
            }

            step.ProgressPercent = projectedProgress;
            if (delta > 0)
            {
                step.ContributorNpcIds.Add(actor.Id);
                step.LastProgressSimHour = ElapsedSimHours;
                step.LastContributorNpcId = actor.Id;
                actor.CrisisContributionsCount++;
            }

            if (step.ProgressPercent >= 100)
            {
                if (isFinalExecStep && CrisisPlan.DifficultySpec.FinalDeploymentHours > 0.01f)
                {
                    // 物理执行摩擦 2：最终全城执行步不再 0 秒瞬间胜利，而是进入真实的物理部署倒计时（2.0~3.8 模拟小时）！
                    if (!CrisisPlan.FinalDeploymentActive)
                    {
                        CrisisPlan.FinalDeploymentActive = true;
                        CrisisPlan.FinalDeploymentRequiredHours = CrisisPlan.DifficultySpec.FinalDeploymentHours;
                        CrisisPlan.FinalDeploymentElapsedHours = 0f;
                        CrisisPlan.FinalDeploymentLeadSummary = $"{actor.Occupation}{actor.Name}";
                        startedDeploymentNow = true;
                    }
                    else
                    {
                        // 已在部署中时，额外有效协同尝试提供适度物理加速（+0.18h，避免几句喊话秒跳完部署期）
                        CrisisPlan.FinalDeploymentElapsedHours += 0.18f;
                    }
                }
                else
                {
                    step.ProgressPercent = 100;
                    step.IsSolved = true;
                    step.SolvedBySummary = $"{actor.Occupation}{actor.Name}";
                    step.SolvedAtSimHour = ElapsedSimHours;
                    completedNow = true;
                }
            }
        }

        // 彻底切断裁判元评语反向污染公共线索池：仅当真正取得显著进展或攻克步骤时，且通过洁净度校验才允许入池！
        if (completedNow || startedDeploymentNow || (eval.Advanced && delta >= 25))
        {
            string unlocked = !string.IsNullOrWhiteSpace(eval.UnlockedClue)
                ? eval.UnlockedClue.Trim()
                : (completedNow ? step.UnlockClueOnComplete : string.Empty);

            if (!string.IsNullOrWhiteSpace(unlocked) && CrisisSolutionPlan.IsCleanCrisisClue(unlocked))
            {
                CrisisPlan.TryAddPublicClue(unlocked);
                if (!actor.KnownClues.Contains(unlocked))
                {
                    actor.KnownClues.Add(unlocked);
                    if (actor.KnownClues.Count > 6) actor.KnownClues.RemoveAt(0);
                }
            }
        }

        string displayFeedback = string.IsNullOrEmpty(frictionNote)
            ? eval.Feedback
            : $"{eval.Feedback}{frictionNote}";

        var record = new CrisisAttemptRecord(
            ElapsedSimHours,
            actor.Id,
            $"{actor.Occupation}{actor.Name}",
            step.StepIndex,
            approach.Length > 48 ? approach[..48] : approach,
            delta > 0,
            completedNow,
            step.ProgressPercent,
            startedDeploymentNow
                ? $"方案通过！全城启动【{step.GoalTitle}】物理部署（预计耗时 {CrisisPlan.FinalDeploymentRequiredHours:F1}h）"
                : displayFeedback);

        CrisisPlan.AttemptHistory.Insert(0, record);
        if (CrisisPlan.AttemptHistory.Count > 32)
            CrisisPlan.AttemptHistory.RemoveAt(CrisisPlan.AttemptHistory.Count - 1);

        actor.PushMemory(ElapsedSimHours, $"[化解尝试] {approach} → {record.Feedback}", (completedNow || startedDeploymentNow) ? 0.96f : 0.80f);

        if (startedDeploymentNow)
        {
            string depHeadline = $"🔧 最终物理部署启动：{actor.Occupation}{actor.Name} 敲定【{step.GoalTitle}】，全城需耗时 {CrisisPlan.FinalDeploymentRequiredHours:F1}h 完成现场部署（同伴协作与自制工具可加速）！";
            RecordTimelineStep("启动部署", depHeadline);
            PushWorldFeedEvent(WorldFeedKind.Milestone, "salute_rally", depHeadline, actor.Id, actor.X, actor.Z);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, depHeadline, actor.X, actor.Z));
        }
        else if (completedNow)
        {
            string headline = $"💡 关键难题突破({CrisisPlan.SolvedStepCount}/{CrisisPlan.TotalStepCount})：{actor.Occupation}{actor.Name} 攻克【{step.GoalTitle}】！{displayFeedback}";
            RecordTimelineStep("危机突破", headline);
            PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", headline, actor.Id, actor.X, actor.Z);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, headline, actor.X, actor.Z));
        }
        else if (delta >= 12)
        {
            string progLine = $"🧩 摸索进展({step.ProgressPercent}%)：{actor.Occupation}{actor.Name} 推进难题探索 — {displayFeedback}";
            PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", progLine, actor.Id, actor.X, actor.Z);
        }
        else if (delta > 0)
        {
            string coolLine = $"⏳ 核验接力({step.ProgressPercent}%)：{actor.Occupation}{actor.Name} 补充辅助印证 — {displayFeedback}";
            PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", coolLine, actor.Id, actor.X, actor.Z);
        }
        else
        {
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "skeptic_eye",
                $"🔍 探索受挫：{actor.Occupation}{actor.Name} 尝试化解失败 — {displayFeedback}",
                actor.Id, actor.X, actor.Z);
        }

        // 若全部破解步骤已完成且灾难尚未摧毁人类，立刻中和灾害并宣告灾前化解大捷！
        if (CrisisPlan.IsFullySolved && AliveCount > 0)
        {
            CompleteDisasterAvertedVictory(actor);
        }

        return completedNow || startedDeploymentNow;
    }

    /// <summary>
    /// 检测裁判评语是否明确指出了核心短板/尚未完成的条件（用于在进度 >= 50% 后阻止靠半成品反复堆满 100%）
    /// </summary>
    public static bool HasCriticalMissingGap(string? feedback)
    {
        if (string.IsNullOrWhiteSpace(feedback)) return false;
        string[] gapTokens = { "缺乏", "尚缺", "仍缺", "缺少", "未能", "尚未", "未涉及", "不足以", "还差", "缺核心", "无全城" };
        for (int i = 0; i < gapTokens.Length; i++)
            if (feedback.Contains(gapTokens[i], StringComparison.Ordinal))
                return true;
        return false;
    }

    private void CompleteDisasterAvertedVictory(NPCAgent? leadActor)
    {
        if (CrisisPlan == null || IsCompleted || AliveCount <= 0) return;
        Array.Clear(Grid.FireIntensity, 0, Grid.FireIntensity.Length);
        Array.Clear(Grid.PathogenDensity, 0, Grid.PathogenDensity.Length);
        Array.Clear(Grid.AnomalyHazard, 0, Grid.AnomalyHazard.Length);
        EndState = SimulationEndState.DisasterAvertedVictory;
        string winHeadline = $"🌟 奇迹！全城齐心协力破解《{CrisisPlan.Title}》({CrisisPlan.DifficultySpec.TierLabel})，成功在灾难失控前化解危机（{AliveCount}/{Agents.Count} 生还）！";
        RecordTimelineStep("化解成功", winHeadline);
        PushWorldFeedEvent(WorldFeedKind.Alliance, "salute_rally", winHeadline, leadActor?.Id ?? -1, leadActor?.X ?? 0f, leadActor?.Z ?? 0f);
        TryFinalizeArchive();
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, winHeadline, leadActor?.X ?? 0f, leadActor?.Z ?? 0f));
    }

    /// <summary>
    /// 推进最终执行步的真实物理部署倒计时；若倒计时归零前未完工，则按已完成前序步骤比例对初始灾场施加真实物理削弱（最多 35%）
    /// </summary>
    private void StepCrisisDeploymentAndMitigation(float dtHours)
    {
        if (CrisisPlan == null || CrisisPlan.IsFullySolved || IsCompleted) return;

        if (RemainingCountdownHours > 0f)
        {
            if (!CrisisPlan.FinalDeploymentActive) return;

            // 真实物理执行效率：缺乏自制工具与 KOL 组织人手时效率较低（0.48x~0.75x），真正齐心协作+装备加持才加速至 1.0x~1.25x
            int responders = 0;
            int toolHelpers = 0;
            int orgMembers = 0;
            for (int i = 0; i < Agents.Count; i++)
            {
                var a = Agents[i];
                if (!a.IsAlive || a.HasEscapedRegion) continue;
                if (a.CrisisContributionsCount > 0) responders++;
                if (a.EquippedTool != null) toolHelpers++;
                if (a.IsKol || a.FollowingKolId != null) orgMembers++;
            }
            int minReq = Math.Max(1, CrisisPlan.DifficultySpec.MinExecutionResponders);
            float manpowerScore = responders / (float)(minReq * 2)
                                + MathF.Min(0.35f, toolHelpers * 0.08f)
                                + MathF.Min(0.35f, orgMembers * 0.05f);
            float eff = Math.Clamp(0.48f + 0.45f * manpowerScore, 0.48f, 1.25f);
            CrisisPlan.FinalDeploymentElapsedHours += dtHours * eff;

            if (CrisisPlan.FinalDeploymentElapsedHours >= CrisisPlan.FinalDeploymentRequiredHours)
            {
                var finalStep = CrisisPlan.GetFinalExecutionStep();
                if (finalStep != null)
                {
                    finalStep.ProgressPercent = 100;
                    finalStep.IsSolved = true;
                    finalStep.SolvedBySummary = string.IsNullOrWhiteSpace(CrisisPlan.FinalDeploymentLeadSummary)
                        ? "全城协同队伍"
                        : CrisisPlan.FinalDeploymentLeadSummary;
                    finalStep.SolvedAtSimHour = ElapsedSimHours;
                }
                CrisisPlan.FinalDeploymentActive = false;
                CompleteDisasterAvertedVictory(leadActor: null);
            }
        }
        else if (!CrisisPlan.IsPartialMitigationApplied)
        {
            // 倒计时归零仍未完成最终部署：灾难照常爆发，但前期已完成破解步骤对初始灾场产生真实物理削弱（最多 35%）
            CrisisPlan.IsPartialMitigationApplied = true;
            CrisisPlan.FinalDeploymentActive = false;
            float mitigation = CrisisPlan.ComputePreIgniteMitigationRatio();
            if (mitigation >= 0.05f)
            {
                CrisisPlan.AppliedMitigationPercent = MathF.Round(mitigation * 100f, 1);
                float keepFactor = 1.0f - mitigation;
                for (int i = 0; i < Grid.FireIntensity.Length; i++)
                {
                    Grid.FireIntensity[i] *= keepFactor;
                    Grid.PathogenDensity[i] *= keepFactor;
                    Grid.AnomalyHazard[i] *= keepFactor;
                }
                string mitMsg = $"⚡ 前期阻断虽未在灾爆前彻底完工，但已完成进度成功物理削弱初始灾场 {CrisisPlan.AppliedMitigationPercent:F0}%！";
                RecordTimelineStep("部分削弱", mitMsg);
                PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", mitMsg, -1, 0f, 0f);
                Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, mitMsg, 0f, 0f));
            }
        }
    }

    private void SeedInitialKols()
    {
        if (Agents.Count == 0 || Config.MaxKols <= 0) return;

        // 首位社区领袖成为初期种子 KOL（不超过 MaxKols）
        Kols.PromoteToKol(Agents[0], KolIdeology.OrderlyEvacuation, null, ElapsedSimHours, isPlayerAppointed: false);
        if (Config.MaxKols <= 1) return;

        // 寻找一位不同性格与职业的市民作为第 2 名初期种子 KOL，后续在演化中自然涌现至 MaxKols 上限（默认 <= 5）
        for (int i = 10; i < Agents.Count; i++)
        {
            if (!Agents[i].IsKol && Agents[i].Traits.Skepticism >= 0.70f && Agents[i].Traits.Conformity <= 0.50f)
            {
                Kols.PromoteToKol(Agents[i], KolIdeology.Denialist, null, ElapsedSimHours, isPlayerAppointed: false);
                break;
            }
        }
    }

    /// <summary>
    /// 装备并广播由 AI 或 NPC 自发发明的任意武器/抗灾工具（消耗少量物资，KOL 还会分发给周围同阵营成员）
    /// </summary>
    public bool EquipAndBroadcastTool(NPCAgent inventor, CraftedTool tool)
    {
        if (!inventor.IsAlive || string.IsNullOrWhiteSpace(tool.Name)) return false;

        // 消耗少量个人物资或势力公粮作为制作原材料（若极度缺粮则仅允许免费捡废料应急制作 1 次）
        if (inventor.IsKol && inventor.FactionSupplies >= 0.6f)
            inventor.FactionSupplies -= 0.6f;
        else if (inventor.SuppliesDays >= 0.65f)
            inventor.SuppliesDays -= 0.35f;

        inventor.EquippedTool = tool;
        inventor.ToolsCraftedCount++;
        Kols.RecordInvention(tool);

        string descTail = string.IsNullOrWhiteSpace(tool.Description) ? "" : $"（{tool.Description}）";
        inventor.PushMemory(ElapsedSimHours, $"自发造出【{tool.Name}】[{tool.GetPrimaryEffectTag()}]{descTail}", 0.90f);

        // 若发明者是 KOL，立刻向附近及全城同阵营追随者推广该工具蓝图（最多 6 人，大幅提升抱团存活率！）
        int shared = 0;
        if (inventor.IsKol)
        {
            _spatial.QueryRadius(inventor, 95f, _neighborBuf);
            for (int i = 0; i < _neighborBuf.Count && shared < 6; i++)
            {
                var f = _neighborBuf[i];
                if (!f.IsAlive || f.FollowingKolId != inventor.Id || f.EquippedTool != null) continue;
                f.EquippedTool = tool.CloneForFollower();
                f.PushMemory(ElapsedSimHours, $"获得领袖 {inventor.Name} 分发的自制工具【{tool.Name}】", 0.80f);
                shared++;
            }
            if (shared < 6)
            {
                for (int i = 0; i < Agents.Count && shared < 6; i++)
                {
                    var f = Agents[i];
                    if (!f.IsAlive || f.FollowingKolId != inventor.Id || f.EquippedTool != null) continue;
                    f.EquippedTool = tool.CloneForFollower();
                    f.PushMemory(ElapsedSimHours, $"收到领袖 {inventor.Name} 传授的阵营蓝图【{tool.Name}】", 0.80f);
                    shared++;
                }
            }
        }

        string shareNote = shared > 0 ? $"，并分发给 {shared} 名同阵营成员" : "";
        RecordTimelineStep("工具发明", $"{inventor.Occupation}{inventor.Name}造出【{tool.Name}】({tool.GetPrimaryEffectTag()}){shareNote}");
        PushWorldFeedEvent(
            WorldFeedKind.Milestone,
            "craft_idea",
            $"🛠️ 造物：{inventor.Occupation}{inventor.Name} 自制【{tool.Name}】({tool.GetPrimaryEffectTag()}){shareNote}",
            inventor.Id, inventor.X, inventor.Z);
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
            NewsAlertSeverity.Info,
            $"🛠️ 自发发明：{inventor.Occupation} {inventor.Name} 造出【{tool.Name}】({tool.GetPrimaryEffectTag()}){shareNote}！",
            inventor.X, inventor.Z));
        return true;
    }

    /// <summary>
    /// 玩家册封任意指定 NPC 为意见领袖 KOL，并赋予其按玩家思想执行的行动路线与自定义口号
    /// </summary>
    public bool AppointPlayerKol(int npcId, KolIdeology ideology, string customManifesto)
    {
        if (npcId < 0 || npcId >= Agents.Count) return false;
        return Kols.PromoteToKol(Agents[npcId], ideology, customManifesto, ElapsedSimHours, isPlayerAppointed: true);
    }

    /// <summary>
    /// 立即强制从人群中自然涌现一名新草根 KOL
    /// </summary>
    public NPCAgent? ForceEmergeKol() =>
        Kols.ForceEmergeOneKol(Agents, _spatial, SocialChaosLevel, ElapsedSimHours, _rng);

    private static List<AppearanceGene> GenerateAppearanceGenes(int worldSeed, IReadOnlyList<NPCAgent> agents)
    {
        var appearanceRng = new Random(worldSeed ^ 0x5A3C19);
        var genes = new List<AppearanceGene>(agents.Count);
        for (int i = 0; i < agents.Count; i++)
            genes.Add(AppearanceGene.Generate(appearanceRng, agents[i]));
        return genes;
    }

    public void BroadcastIntervention(InfoSourceType sourceType, float claimedConfidence, string memoryNote)
    {
        for (int i = 0; i < Agents.Count; i++)
        {
            var npc = Agents[i];
            if (!npc.IsAlive) continue;
            BeliefPropagator.ApplyMessage(npc, sourceType, claimedConfidence, ElapsedSimHours, relationTrust: 0.55f);
            if (!string.IsNullOrEmpty(memoryNote))
                npc.PushMemory(ElapsedSimHours, memoryNote, 0.75f);
        }
    }

    private List<NPCAgent> SpawnAgents(WorldScaleConfig cfg, IReadOnlyList<VeteranSurvivorRecord>? inheritedVeterans = null)
    {
        var list = new List<NPCAgent>(cfg.PopulationCount);

        // 筛选城区与郊区带人行道的铺装道路作为居民初始街道
        var cityEdges = new List<int>(Roads.Edges.Count);
        for (int i = 0; i < Roads.Edges.Count; i++)
        {
            var e = Roads.Edges[i];
            if (e.Type == RoadType.DirtTrack) continue;
            var na = Roads.Nodes[e.FromNodeId];
            var nb = Roads.Nodes[e.ToNodeId];
            if (na.Z < Layout.WildernessStartZ + 6f || nb.Z < Layout.WildernessStartZ + 6f) continue;
            cityEdges.Add(e.Id);
        }
        if (cityEdges.Count == 0)
            for (int i = 0; i < Roads.Edges.Count; i++) cityEdges.Add(i);

        var usedNames = new HashSet<string>(cfg.PopulationCount);
        var demoRng = new Random(cfg.Seed ^ 0x3C71A9);
        int vetCount = inheritedVeterans != null ? Math.Min(cfg.PopulationCount, inheritedVeterans.Count) : 0;
        StartingVeteranCount = vetCount;
        StartingNewcomerCount = cfg.PopulationCount - vetCount;

        for (int i = 0; i < cfg.PopulationCount; i++)
        {
            bool isVeteran = i < vetCount && inheritedVeterans != null;
            VeteranSurvivorRecord? vet = isVeteran ? inheritedVeterans![i] : null;

            AgentRole role;
            string npcName;
            string occupation;
            NpcGender gender;
            int age;
            BodyBuild build;
            AgentTraits traits;
            string personaBio = string.Empty;

            if (vet != null)
            {
                role = vet.Role;
                npcName = vet.Name;
                occupation = vet.Occupation;
                if (vet.Age > 0)
                {
                    gender = vet.Gender;
                    age = Math.Clamp(vet.Age, 12, 80);
                    build = vet.Build;
                }
                else
                {
                    (gender, age, build) = NpcIdentityGenerator.InferFallbackDemographics(npcName, occupation, role, demoRng);
                }
                traits = vet.ToTraits();
                personaBio = vet.PersonaBio;
                usedNames.Add(npcName);
            }
            else
            {
                role = i < 10 ? AgentRole.CommunityLeader
                    : i % 15 == 0 ? AgentRole.Doctor
                    : i % 17 == 0 ? AgentRole.Police
                    : i % 19 == 0 ? AgentRole.Engineer
                    : AgentRole.Civilian;
                (npcName, occupation, gender, age, build) = NpcIdentityGenerator.GenerateWithDemographics(demoRng, role, usedNames);

                // 按年龄段注入温和的统计性格先验（保持高度个体多样性，而非刻板一致）
                var ag = age < 18 ? AgeGroup.Youth : age < 35 ? AgeGroup.YoungAdult : age < 55 ? AgeGroup.MiddleAged : AgeGroup.Senior;
                float risk = (float)_rng.NextDouble();
                float conf = (float)_rng.NextDouble();
                float altr = role is AgentRole.Doctor or AgentRole.CommunityLeader ? 0.6f + (float)_rng.NextDouble() * 0.4f : (float)_rng.NextDouble();
                float auth = (float)_rng.NextDouble();
                float skep = (float)_rng.NextDouble();
                float resi = 0.2f + (float)_rng.NextDouble() * 0.8f;

                switch (ag)
                {
                    case AgeGroup.Youth:
                        conf = Math.Clamp(conf + 0.12f, 0f, 1f);
                        skep = Math.Clamp(skep - 0.10f, 0f, 1f);
                        resi = Math.Clamp(resi - 0.10f, 0.15f, 1f);
                        break;
                    case AgeGroup.MiddleAged:
                        risk = Math.Clamp(risk + 0.06f, 0f, 1f);
                        resi = Math.Clamp(resi + 0.08f, 0.20f, 1f);
                        break;
                    case AgeGroup.Senior:
                        skep = Math.Clamp(skep + 0.14f, 0f, 1f);
                        auth = Math.Clamp(auth + 0.08f, 0f, 1f);
                        conf = Math.Clamp(conf - 0.08f, 0f, 1f);
                        break;
                }

                traits = new AgentTraits
                {
                    RiskAversion = risk,
                    Conformity = conf,
                    Altruism = altr,
                    AuthorityTrust = auth,
                    Skepticism = skep,
                    Resilience = resi
                };
            }

            int edgeId = role == AgentRole.Doctor && _rng.NextDouble() < 0.50
                ? Roads.FindNearestEdgeId(Layout.HospitalPoint.X, Layout.HospitalPoint.Z, allowOffRoad: false)
                : cityEdges[_rng.Next(cityEdges.Count)];

            float progress = 0.08f + (float)_rng.NextDouble() * 0.84f;
            float lateral = (float)(_rng.NextDouble() * 2 - 1) * 0.85f;
            var (sx, sz, dirX, dirZ) = Roads.SampleSidewalkPose(edgeId, progress, lateral);
            (sx, sz) = Layout.PushOutOfBuildings(sx, sz, radius: 0.75f);

            var npc = new NPCAgent
            {
                Id = i,
                Name = npcName,
                Role = role,
                Occupation = occupation,
                Gender = gender,
                Age = age,
                Build = build,
                PersonaBio = personaBio,
                SurvivedGenerations = vet?.SurvivedRounds ?? 0,
                VeteranBestToolHint = vet?.BestToolHint ?? string.Empty,
                X = sx, Z = sz, HomeX = sx, HomeZ = sz, TargetX = sx, TargetZ = sz,
                HeadingX = dirX, HeadingZ = dirZ,
                WalkEdgeId = edgeId,
                WalkPrevNodeId = Roads.Edges[edgeId].FromNodeId,
                WalkProgress = progress,
                WalkLateralOffset = lateral,
                // 经历过前世灾难的老兵天生警觉度略高于毫无防备的新人，但仍由其 AI 自主判断
                DisasterConfidence = vet != null ? 0.34f : (role is AgentRole.Police or AgentRole.Engineer ? 0.22f : 0.08f),
                SuppliesDays = 1.5f + (float)_rng.NextDouble() * 4.5f,
                Traits = traits
            };

            if (vet != null && vet.CarryoverMemories.Count > 0)
            {
                for (int m = 0; m < vet.CarryoverMemories.Count; m++)
                {
                    string lesson = vet.CarryoverMemories[m];
                    npc.VeteranLessons.Add(lesson);
                }
                // 将最近一条前世生死记忆写入本轮初始记忆，便于观察者面板直观查阅与 AI 自然回忆
                npc.PushMemory(0f, $"[前世记忆·已活{vet.SurvivedRounds}轮] {vet.CarryoverMemories[0]}", 0.92f);
            }
            if (vet != null && vet.PersonalInsights != null && vet.PersonalInsights.Count > 0)
            {
                // 老兵跨代回归只保留 1 条最新/最具代表性的前世核心心得，天然空出第 2 个槽位迎接本轮新灾难感悟，避免前世旧模因锁死全城记忆
                npc.PushPersonalInsight(vet.PersonalInsights[0]);
            }

            list.Add(npc);
        }
        return list;
    }

    private List<VehicleAgent> SpawnVehicles(WorldScaleConfig cfg)
    {
        var list = new List<VehicleAgent>(cfg.VehicleCount);

        var pavedUrbanEdges = new List<int>(Roads.Edges.Count);
        for (int i = 0; i < Roads.Edges.Count; i++)
        {
            var e = Roads.Edges[i];
            if (e.IsOffRoadOnly) continue;
            var na = Roads.Nodes[e.FromNodeId];
            if (na.IsSafeZoneExit) continue;
            pavedUrbanEdges.Add(e.Id);
        }
        if (pavedUrbanEdges.Count == 0)
            for (int i = 0; i < Roads.Edges.Count; i++) pavedUrbanEdges.Add(i);

        for (int i = 0; i < cfg.VehicleCount; i++)
        {
            var type = i % 25 == 0 ? VehicleType.EvacuationBus
                : i % 20 == 0 ? VehicleType.EmergencyRescue
                : i % 12 == 0 ? VehicleType.OffRoad
                : VehicleType.PrivateCar;

            int edgeId = pavedUrbanEdges[_rng.Next(pavedUrbanEdges.Count)];
            float progress = 0.12f + (float)_rng.NextDouble() * 0.76f;
            int laneSlot = i & 1;
            var (vx, vz, dirX, dirZ) = Roads.SampleVehiclePose(edgeId, progress, laneSlot);

            var v = VehicleAgent.Create(i, type, vx, vz);
            v.Fuel = v.MaxFuel * (v.HasPriorityRightOfWay
                ? (0.55f + (float)_rng.NextDouble() * 0.40f)
                : (0.38f + (float)_rng.NextDouble() * 0.57f));
            v.CurrentEdgeId = edgeId;
            v.PreviousNodeId = Roads.Edges[edgeId].FromNodeId;
            v.LaneSlot = laneSlot;
            v.EdgeProgress = progress;
            v.HeadingX = dirX;
            v.HeadingZ = dirZ;
            v.TurnBlend = 1f;
            list.Add(v);
        }
        return list;
    }

    public void Step(float dtSec, float simHoursPerSec = DefaultSimHoursPerSec)
    {
        if (IsCompleted) return;

        _tickSw.Restart();

        float dtHours = dtSec * simHoursPerSec;
        ElapsedSimHours += dtHours;
        RemainingCountdownHours -= dtHours;

        // 防止无头压测模式无人消费 VFX 与快讯队列导致无限增长
        if (Grid.PendingVfxEvents.Count > 48)
            Grid.PendingVfxEvents.RemoveRange(0, Grid.PendingVfxEvents.Count - 24);
        if (Grid.PendingNewsAlerts.Count > 48)
            Grid.PendingNewsAlerts.RemoveRange(0, Grid.PendingNewsAlerts.Count - 24);

        // 1. 灾难前兆、引爆与网格扩散
        foreach (var d in Disasters)
        {
            if (RemainingCountdownHours > 0f)
                d.OnPrecursorTick(Grid, Agents, RemainingCountdownHours, ElapsedSimHours);
            else if (!d.IsActive)
            {
                d.OnIgnite(Grid, Agents, ElapsedSimHours);
                RecordTimelineStep("灾难爆发", $"{d.Name}正式爆发，全城进入生死自救阶段");
            }

            d.OnGridTick(Grid, dtSec);
        }

        // 1.5 推进最终物理部署倒计时；若灾爆时未完工则按已完成前序步骤比例对初始灾场施加真实物理削弱
        StepCrisisDeploymentAndMitigation(dtHours);
        if (IsCompleted)
        {
            _tickSw.Stop();
            _totalTickMs += _tickSw.Elapsed.TotalMilliseconds;
            _tickCount++;
            return;
        }

        // 限频重算 128×128 避险流场（每 3 秒且任意物理高危格数变化时重算，涵盖火焰、原创异变场与病原体）
        _flowFieldTimerSec += dtSec;
        if (RemainingCountdownHours <= 0f && _flowFieldTimerSec >= 3.0f)
        {
            _flowFieldTimerSec = 0f;
            int hazardCells = CountActiveHazardCells();
            if (hazardCells != _lastFireCellCount)
            {
                _lastFireCellCount = hazardCells;
                _evacFlowField.BakeToGoals(Layout.SafeZoneCamps, NavGrid, Grid);
            }
        }

        // 2. 重建空间哈希、KOL 物资/外交系统（纯 AI 模式下仅运行客观物资消耗与计数，不跑概率洗脑与骰子外交）与道路负荷重置
        _spatial.Rebuild(Agents);
        Kols.Step(Agents, _spatial, Grid, SocialChaosLevel, ElapsedSimHours, dtSec, dtHours, _rng, Config.PureAiMode);
        Roads.ResetStepLoads();

        foreach (var d in Disasters)
            d.OnRoadImpact(Grid, Roads, dtSec);

        // 限频重算道路撤离最短路
        _roadRouteTimerSec += dtSec;
        if (_roadRouteTimerSec >= 4.0f)
        {
            _roadRouteTimerSec = 0f;
            Roads.RebuildEvacuationRouting();
        }

        // 3. 分帧切片执行信念传播与 Utility AI（每步更新 1/10 人口）
        int sliceCount = 10;
        int sliceSize = Math.Max(1, (Agents.Count + sliceCount - 1) / sliceCount);
        int start = (_aiSliceCursor % sliceCount) * sliceSize;
        int end = Math.Min(Agents.Count, start + sliceSize);
        _aiSliceCursor++;

        for (int i = start; i < end; i++)
        {
            var npc = Agents[i];
            if (!npc.IsAlive) continue;

            _spatial.QueryRadius(npc, 40f, _neighborBuf);
            BeliefPropagator.UpdatePanic(npc, _neighborBuf, RemainingCountdownHours, dtSec * sliceCount * 0.35f);

            if (_neighborBuf.Count > 0 && _rng.NextDouble() < 0.40)
            {
                var peer = _neighborBuf[_rng.Next(_neighborBuf.Count)];
                float trust = peer.Role is AgentRole.CommunityLeader or AgentRole.Doctor or AgentRole.Police ? 0.72f : 0.40f;
                BeliefPropagator.ApplyMessage(npc, InfoSourceType.SocialChat, peer.DisasterConfidence, ElapsedSimHours, trust);
            }

            // 纯 AI 独立人格模式下彻底禁用 UtilityEvaluator 公式替 NPC 做选择！一切动作严格等待并执行 AI 亲定结果
            if (Config.PureAiMode) continue;

            npc.ActionLockTimer -= dtSec * sliceCount;
            if (npc.ActionLockTimer <= 0f)
            {
                float hazard = Grid.SampleHazardAt(npc.X, npc.Z);
                KolIdeology activeIdeology = KolIdeology.None;
                float ideologyWeight = 0f;
                IReadOnlyDictionary<ActionType, float>? customKolBiases = null;

                if (npc.IsKol)
                {
                    activeIdeology = npc.Ideology;
                    ideologyWeight = 1.0f;
                    customKolBiases = npc.CustomActionBiases;
                }
                else if (npc.FollowingKolId is int kid && kid >= 0 && kid < Agents.Count && Agents[kid].IsAlive && Agents[kid].IsKol)
                {
                    activeIdeology = Agents[kid].Ideology;
                    ideologyWeight = npc.Allegiance;
                    customKolBiases = Agents[kid].CustomActionBiases;
                }

                var nextAction = UtilityEvaluator.Evaluate(npc, hazard, SocialChaosLevel, ElapsedSimHours, activeIdeology, ideologyWeight, customKolBiases);
                if (nextAction != npc.CurrentAction)
                {
                    npc.CurrentAction = nextAction;
                    npc.ActionLockTimer = 6f;
                    OnNpcActionChanged(npc);
                }
            }
        }

        // 4. 收集活体僵尸索引（供载具撞飞僵尸与行人近身跨路逃生复用），推进载具与行人
        _aliveZombieIndices.Clear();
        for (int i = 0; i < Agents.Count; i++)
            if (Agents[i].IsZombie) _aliveZombieIndices.Add(i);

        StepVehicles(dtSec);

        // 5. 行人默认沿人行道顺滑行进，近身遇火/遇尸灵活跨路切线逃生
        StepAgents(dtSec);

        // 5.2 结算全城自建防空洞/庇护所防护、掩体耐久磨损与储粮配给，以及城郊固定停机坪应急直升机加油/检修/登机/起飞脱离
        StepSheltersAndRegionalEscape(dtSec, dtHours);

        // 5.5 结算 NPC 自制武器与工具的 5 维物理抗灾效果（灭火 / 抗疫救治 / 反杀僵尸 / 抛锚车现场加油）
        StepCraftedTools(dtSec);

        // 6. 灾难实体伤害结算 + 突发意外伤病与持续失血演化 + 掠夺者抢粮冲突 + 面对面互助/线索/传授
        foreach (var d in Disasters)
            d.OnEntityTick(Grid, Agents, Vehicles, dtSec, ElapsedSimHours, _rng);

        StepAfflictionsAndAccidents(dtSec);
        StepRelicExposureAndDiscovery(dtSec);
        StepFaceToFaceExchanges(dtSec);
        StepLootConflicts(dtSec);
        DetectAndBroadcastDeaths();

        EnforceZombieBuildingCollision();
        Roads.SampleMetrics();

        // 7. 双终局实时判定：全员死亡 -> 灾难一方立刻获胜；倒计时与灾后周期结束仍有活口 -> 人类幸存
        int aliveNow = 0;
        for (int i = 0; i < Agents.Count; i++)
            if (Agents[i].IsAlive) aliveNow++;
        AliveCount = aliveNow;

        if (aliveNow == 0)
        {
            EndState = SimulationEndState.DisasterVictory;
            RecordTimelineStep("终局", "全员覆灭，灾难一方获胜");
            TryFinalizeArchive();
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Critical,
                "☠️ 终局判定：全城幸存者归零，灾难一方获得最终胜利！",
                0f, 0f));
        }
        else if (RemainingCountdownHours <= -Config.PostDisasterHours)
        {
            EndState = SimulationEndState.SurvivorsVictory;
            RecordTimelineStep("终局", $"灾后考验结束，{aliveNow}/{Agents.Count} ({aliveNow * 100f / Math.Max(1, Agents.Count):F1}%) 成功生还");
            TryFinalizeArchive();
            string archiveTag = LastArchiveOutcome is { Archived: true } ? "（高存活流程已收入抗灾资料馆！）" : "";
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Info,
                $"🏆 终局判定：灾后求生阶段结束，共有 {aliveNow} 名人类成功活到了最后！{archiveTag}",
                0f, Layout.SafeZoneZ));
        }

        _tickSw.Stop();
        _totalTickMs += _tickSw.Elapsed.TotalMilliseconds;
        _tickCount++;
    }

    private int CountActiveHazardCells()
    {
        int count = 0;
        var fire = Grid.FireIntensity;
        var anom = Grid.AnomalyHazard;
        var path = Grid.PathogenDensity;
        for (int i = 0; i < fire.Length; i++)
            if (fire[i] > 0.15f || anom[i] > 0.20f || path[i] > 0.35f) count++;
        return count;
    }

    private void StepVehicles(float dtSec)
    {
        for (int e = 0; e < _edgeVehicles.Length; e++)
            _edgeVehicles[e].Clear();

        bool cityWideEvac = RemainingCountdownHours <= 4.0f || SocialChaosLevel > 0.25f;

        for (int i = 0; i < Vehicles.Count; i++)
        {
            var v = Vehicles[i];
            if (v.CurrentEdgeId < 0 || v.CurrentEdgeId >= _edgeVehicles.Length) continue;
            _edgeVehicles[v.CurrentEdgeId].Add(i);

            if (!v.IsAbandoned)
            {
                Roads.Edges[v.CurrentEdgeId].CurrentLoad += v.RoadLoadEquivalent;
                if (!v.IsEvacuating && (v.PassengerIds.Count > 0 || cityWideEvac))
                    v.IsEvacuating = true;
            }
        }

        for (int eId = 0; eId < _edgeVehicles.Length; eId++)
        {
            var bucket = _edgeVehicles[eId];
            int count = bucket.Count;
            if (count == 0) continue;

            // 原地插入排序（零 GC）：EdgeProgress 大的前车在前
            for (int a = 1; a < count; a++)
            {
                int keyIdx = bucket[a];
                float keyProg = Vehicles[keyIdx].EdgeProgress;
                int b = a - 1;
                while (b >= 0 && Vehicles[bucket[b]].EdgeProgress < keyProg)
                {
                    bucket[b + 1] = bucket[b];
                    b--;
                }
                bucket[b + 1] = keyIdx;
            }

            var edge = Roads.Edges[eId];
            float invLen = 1f / MathF.Max(1f, edge.LengthMeters);
            float minGapProgress = 7.2f * invLen;

            float frontProg0 = 2f, frontProg1 = 2f;
            float frontSpeed0 = 99f, frontSpeed1 = 99f;

            for (int k = 0; k < count; k++)
            {
                var v = Vehicles[bucket[k]];
                int laneKey = edge.Lanes >= 2 ? (v.LaneSlot & 1) : 0;

                if (v.IsAbandoned || v.IsDestroyed)
                {
                    if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = 0f; }
                    else { frontProg1 = v.EdgeProgress; frontSpeed1 = 0f; }
                    v.CurrentSpeedMps = 0f;
                    continue;
                }

                // 汽车载有易燃汽油，进入高热火海极易触发油箱烤爆殉爆
                float vFire = Grid.FireIntensity[Grid.ToCellIndex(v.X, v.Z)];
                if (vFire > 0.42f && v.Fuel > 4f && _rng.NextDouble() < 0.18f * vFire * dtSec)
                {
                    DetonateVehicleByFire(v, edge);
                    if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = 0f; }
                    else { frontProg1 = v.EdgeProgress; frontSpeed1 = 0f; }
                    continue;
                }

                float bprSpeed = edge.ComputeActualSpeedMps(v.HasPriorityRightOfWay);
                float maxSpeed = MathF.Min(v.FreeSpeedMps, bprSpeed);

                // 若前方 14m 处突发烈火且尚未被彻底堵死，稍微放缓以在路口拐弯避火或冲过边缘
                float probeFire = Grid.FireIntensity[Grid.ToCellIndex(v.X + v.HeadingX * 14f, v.Z + v.HeadingZ * 14f)];
                if (probeFire > 0.55f && vFire < 0.25f)
                    maxSpeed = MathF.Min(maxSpeed, 4.5f);

                float frontProg = laneKey == 0 ? frontProg0 : frontProg1;
                float frontSpeed = laneKey == 0 ? frontSpeed0 : frontSpeed1;
                float gap = frontProg - v.EdgeProgress;

                // 双车道变道绕行：若本车道前方被抛锚/慢车堵住，且相邻车道前方通畅，自动变道超车避免一辆抛锚车拖死整条主干道
                if (edge.Lanes >= 2 && gap < minGapProgress * 2.2f && frontSpeed < 1.5f)
                {
                    int altLane = laneKey ^ 1;
                    float altFrontProg = altLane == 0 ? frontProg0 : frontProg1;
                    float altFrontSpeed = altLane == 0 ? frontSpeed0 : frontSpeed1;
                    float altGap = altFrontProg - v.EdgeProgress;
                    if (altGap > minGapProgress * 2.4f && (altFrontSpeed > frontSpeed + 1.5f || altGap > gap + minGapProgress * 1.2f))
                    {
                        v.LaneSlot = altLane;
                        laneKey = altLane;
                        frontProg = altFrontProg;
                        frontSpeed = altFrontSpeed;
                        gap = altGap;
                    }
                }

                if (gap < minGapProgress)
                {
                    maxSpeed = MathF.Min(maxSpeed, frontSpeed * 0.5f);
                    if (gap < minGapProgress * 0.65f) maxSpeed = 0f;
                }
                else if (gap < minGapProgress * 2.2f)
                {
                    float t = (gap - minGapProgress) / (minGapProgress * 1.2f);
                    maxSpeed = MathF.Min(maxSpeed, frontSpeed + (maxSpeed - frontSpeed) * t);
                }

                v.CurrentSpeedMps = maxSpeed;

                // 消耗汽油（真实物理比例）：
                // - 平时和平窗口（>8h）且无撤离乘客的背景巡游车会在城区正常补油，绝不在灾前白白跑干油把整城堵成废弃车场；
                // - 一旦载有撤离乘客、或进入临爆 <= 8h / 灾爆期，全面切入真实存量耗油，耗尽后抛锚全员徒步！
                float movedMeters = maxSpeed * dtSec;
                bool activeFuelCrisis = v.PassengerIds.Count > 0 || RemainingCountdownHours <= 8.0f || cityWideEvac;
                if (activeFuelCrisis)
                {
                    v.Fuel = MathF.Max(0f, v.Fuel - (movedMeters * v.FuelBurnPerMeter + 0.008f * dtSec));
                }
                else
                {
                    v.Fuel = MathF.Max(v.MaxFuel * 0.45f, v.Fuel - movedMeters * v.FuelBurnPerMeter * 0.35f);
                }
                if (v.Fuel <= 0.001f)
                {
                    v.Fuel = 0f;
                    v.OutOfFuel = true;
                    v.IsAbandoned = true;
                    v.CurrentSpeedMps = 0f;
                    edge.Blockage = MathF.Min(0.95f, edge.Blockage + 0.06f);
                    Roads.TotalAbandonedVehicles++;
                    DisembarkAllPassengers(v, "车辆汽油耗尽熄火抛锚，被迫下车徒步逃生！");

                    if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = 0f; }
                    else { frontProg1 = v.EdgeProgress; frontSpeed1 = 0f; }
                    continue;
                }

                if (maxSpeed < 1.2f && v.Type == VehicleType.PrivateCar && v.IsEvacuating && activeFuelCrisis)
                {
                    v.StuckSeconds += dtSec;
                    if (v.StuckSeconds > 36f)
                    {
                        v.IsAbandoned = true;
                        edge.Blockage = MathF.Min(0.95f, edge.Blockage + 0.08f);
                        Roads.TotalAbandonedVehicles++;
                        DisembarkAllPassengers(v, "前方严重死锁，被迫弃车沿人行道徒步逃生");

                        if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = 0f; }
                        else { frontProg1 = v.EdgeProgress; frontSpeed1 = 0f; }
                        continue;
                    }
                }
                else
                {
                    v.StuckSeconds = MathF.Max(0f, v.StuckSeconds - dtSec * 0.6f);
                }

                float nextProg = v.EdgeProgress + movedMeters * invLen;
                if (gap < 1.5f && nextProg > frontProg - minGapProgress * 0.85f)
                    nextProg = MathF.Max(v.EdgeProgress, frontProg - minGapProgress * 0.85f);

                v.EdgeProgress = nextProg;

                if (laneKey == 0) { frontProg0 = v.EdgeProgress; frontSpeed0 = maxSpeed; }
                else { frontProg1 = v.EdgeProgress; frontSpeed1 = maxSpeed; }

                if (v.EdgeProgress >= 1f)
                {
                    int arrivedNode = edge.ToNodeId;
                    var nb = Roads.Nodes[arrivedNode];

                    if (nb.IsSafeZoneExit && v.PassengerIds.Count > 0)
                    {
                        foreach (int pid in v.PassengerIds)
                        {
                            var p = Agents[pid];
                            p.VehicleId = null;
                            p.X = nb.X + (float)(_rng.NextDouble() * 2 - 1) * 10f;
                            p.Z = nb.Z - 4f - (float)_rng.NextDouble() * 10f;
                            p.TargetX = p.X;
                            p.TargetZ = p.Z;
                            p.InSafeZone = true;
                            p.PushMemory(ElapsedSimHours, "乘车顺利穿越出城主干道抵达北山安全区", 0.9f);
                        }
                        v.PassengerIds.Clear();
                    }

                    int nextEdgeId = SelectFireSafeVehicleEdge(v, arrivedNode, edge.FromNodeId, nb.IsSafeZoneExit);

                    if (nextEdgeId >= 0)
                    {
                        // 记录转弯起点，用于路口丝滑过弯插值
                        v.TurnStartX = v.X;
                        v.TurnStartZ = v.Z;
                        v.TurnStartDirX = v.HeadingX;
                        v.TurnStartDirZ = v.HeadingZ;
                        v.TurnBlend = 0f;

                        v.PreviousNodeId = arrivedNode;
                        v.CurrentEdgeId = nextEdgeId;
                        v.EdgeProgress = 0.01f;
                    }
                    else
                    {
                        v.EdgeProgress = 0.98f;
                    }
                }

                var (tx, tz, tDirX, tDirZ) = Roads.SampleVehiclePose(v.CurrentEdgeId, v.EdgeProgress, v.LaneSlot);

                // 路口/弯道平滑过渡（在进入新路段前 ~0.6 秒内平滑融入目标车道与切线朝向）
                if (v.TurnBlend < 1f)
                {
                    float blendSpeed = MathF.Max(1.6f, maxSpeed * 0.14f);
                    v.TurnBlend = MathF.Min(1f, v.TurnBlend + dtSec * blendSpeed);
                    float s = v.TurnBlend * v.TurnBlend * (3f - 2f * v.TurnBlend);

                    v.X = v.TurnStartX + (tx - v.TurnStartX) * s;
                    v.Z = v.TurnStartZ + (tz - v.TurnStartZ) * s;

                    float hx = v.TurnStartDirX + (tDirX - v.TurnStartDirX) * s;
                    float hz = v.TurnStartDirZ + (tDirZ - v.TurnStartDirZ) * s;
                    float hLen = MathF.Sqrt(hx * hx + hz * hz);
                    if (hLen > 0.001f) { v.HeadingX = hx / hLen; v.HeadingZ = hz / hLen; }
                }
                else
                {
                    v.X = tx;
                    v.Z = tz;
                    v.HeadingX = tDirX;
                    v.HeadingZ = tDirZ;
                }

                // 高速行驶中的载具可直接撞开/撞飞拦路僵尸！
                if (_aliveZombieIndices.Count > 0 && maxSpeed >= 3.0f)
                    RamNearbyZombies(v, maxSpeed);

                foreach (int pid in v.PassengerIds)
                {
                    var p = Agents[pid];
                    if (!p.IsAlive) continue;
                    p.X = v.X;
                    p.Z = v.Z;
                    p.HeadingX = v.HeadingX;
                    p.HeadingZ = v.HeadingZ;
                }
            }
        }
    }

    private void DisembarkAllPassengers(VehicleAgent v, string memoryNote)
    {
        for (int i = 0; i < v.PassengerIds.Count; i++)
        {
            int pid = v.PassengerIds[i];
            if (pid < 0 || pid >= Agents.Count) continue;
            var p = Agents[pid];
            p.VehicleId = null;
            p.WalkEdgeId = v.CurrentEdgeId;
            p.WalkProgress = v.EdgeProgress;
            p.PushMemory(ElapsedSimHours, memoryNote, 0.86f);
        }
        v.PassengerIds.Clear();
    }

    private void DetonateVehicleByFire(VehicleAgent v, RoadEdge edge)
    {
        v.IsDestroyed = true;
        v.IsAbandoned = true;
        v.Fuel = 0f;
        v.CurrentSpeedMps = 0f;
        edge.Blockage = MathF.Min(0.96f, edge.Blockage + 0.22f);
        Roads.TotalAbandonedVehicles++;

        int vCell = Grid.ToCellIndex(v.X, v.Z);
        Grid.FireIntensity[vCell] = MathF.Max(Grid.FireIntensity[vCell], 0.95f);
        Grid.SmokeDensity[vCell] = MathF.Min(1f, Grid.SmokeDensity[vCell] + 0.65f);
        Grid.PendingVfxEvents.Add(new DisasterVfxEvent(DisasterVfxType.BombExplosion, v.X, v.Z, Grid.CellSize * 1.1f, 0.92f));
        PushWorldFeedEvent(
            WorldFeedKind.Conflict,
            "fire_panic",
            $"💥 车辆殉爆：逃生车辆被大火烤爆油箱炸毁（车内{v.PassengerIds.Count}人受波及）！",
            v.PassengerIds.Count > 0 ? v.PassengerIds[0] : -1, v.X, v.Z);

        for (int i = 0; i < v.PassengerIds.Count; i++)
        {
            int pid = v.PassengerIds[i];
            if (pid < 0 || pid >= Agents.Count) continue;
            var p = Agents[pid];
            p.VehicleId = null;
            if (!p.IsAlive) continue;
            p.Health -= 0.85f;
            if (p.Health <= 0f)
            {
                p.Health = 0f;
                p.CurrentAction = ActionType.Dead;
                p.CauseOfDeath = DeathCause.Fire;
                p.PushMemory(ElapsedSimHours, "所乘车辆被大火烤爆油箱殉爆遇难！", 1.0f);
            }
            else
            {
                p.WalkEdgeId = -1;
                p.Panic = 1.0f;
                p.PushMemory(ElapsedSimHours, "车辆油箱遇火爆炸，带伤跳车逃生！", 0.95f);
            }
        }
        v.PassengerIds.Clear();
    }

    private int SelectFireSafeVehicleEdge(VehicleAgent v, int arrivedNode, int prevNode, bool isSafeExit)
    {
        int preferred = -1;
        if (v.IsEvacuating && !isSafeExit)
            preferred = Roads.GetEvacuationNextEdge(arrivedNode, v.CanUseOffRoad);
        if (preferred < 0)
            preferred = Roads.PickCruiseNextEdge(arrivedNode, prevNode, v.CanUseOffRoad, _rng);

        if (preferred >= 0 && SampleEdgeFire(preferred) <= 0.22f)
            return preferred;

        // 默认道路着火：主动绕开火焰，挑选火势最低的替代出边！
        var outs = Roads.Nodes[arrivedNode].OutgoingEdgeIds;
        int safest = preferred;
        float lowestFire = preferred >= 0 ? SampleEdgeFire(preferred) : float.MaxValue;
        for (int i = 0; i < outs.Count; i++)
        {
            int candId = outs[i];
            var ce = Roads.Edges[candId];
            if (ce.IsOffRoadOnly && !v.CanUseOffRoad) continue;
            if (ce.Integrity <= 0.05f || ce.Blockage >= 0.90f) continue;
            if (ce.ToNodeId == prevNode && outs.Count > 1) continue;

            float f = SampleEdgeFire(candId);
            if (f < lowestFire - 0.05f)
            {
                lowestFire = f;
                safest = candId;
            }
        }
        return safest;
    }

    private float SampleEdgeFire(int edgeId)
    {
        var e = Roads.Edges[edgeId];
        var na = Roads.Nodes[e.FromNodeId];
        var nb = Roads.Nodes[e.ToNodeId];
        // 统一采样全物理危险度（火焰 + 异变场 + 烟雾 + 病原体），让车与人的安全绕行不再对非火灾灾难失明
        float hMid = Grid.SampleHazardAt((na.X + nb.X) * 0.5f, (na.Z + nb.Z) * 0.5f);
        float hEnd = Grid.SampleHazardAt(nb.X, nb.Z);
        return MathF.Max(hMid, hEnd);
    }

    private void RamNearbyZombies(VehicleAgent v, float speedMps)
    {
        const float hitR2 = 3.8f * 3.8f;
        float half = Config.MapSizeMeters * 0.48f;
        bool rammedAny = false;

        for (int zi = 0; zi < _aliveZombieIndices.Count; zi++)
        {
            var z = Agents[_aliveZombieIndices[zi]];
            if (!z.IsZombie) continue;
            float dx = z.X - v.X;
            float dz = z.Z - v.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 > hitR2) continue;

            // 将拦路僵尸沿车头侧前方狠狠撞飞 6~9 米，高速直接碾压消灭！
            float sideSign = (dx * -v.HeadingZ + dz * v.HeadingX) >= 0f ? 1f : -1f;
            float knockDist = 6.0f + MathF.Min(4.0f, speedMps * 0.25f);
            float pushX = v.HeadingX * 0.55f + (-v.HeadingZ * sideSign) * 0.83f;
            float pushZ = v.HeadingZ * 0.55f + (v.HeadingX * sideSign) * 0.83f;

            float nx = Math.Clamp(z.X + pushX * knockDist, -half, half);
            float nz = Math.Clamp(z.Z + pushZ * knockDist, -half, half);
            (z.X, z.Z) = Layout.PushOutOfBuildings(nx, nz, radius: 0.7f);

            if (speedMps >= 7.5f)
            {
                z.IsZombie = false;
                z.Health = 0f;
                z.CurrentAction = ActionType.Dead;
                z.CauseOfDeath = DeathCause.ChaosTrample;
                z.PushMemory(ElapsedSimHours, "拦路时被高速冲锋的逃生车辆直接撞飞消灭", 1.0f);
            }

            v.ZombiesRammed++;
            v.Fuel = MathF.Max(0f, v.Fuel - 0.8f);
            rammedAny = true;
        }

        if (rammedAny && v.PassengerIds.Count > 0)
        {
            var driver = Agents[v.PassengerIds[0]];
            if (driver.IsAlive && (v.ZombiesRammed == 1 || v.ZombiesRammed % 5 == 0))
                driver.PushMemory(ElapsedSimHours, $"驾车高速撞开拦路尸群强行突围（累计撞飞 {v.ZombiesRammed} 只）！", 0.85f);
        }
    }

    private void StepAgents(float dtSec)
    {
        float half = Config.MapSizeMeters * 0.5f;
        float safeZoneZ = Layout.SafeZoneZ;
        int alive = 0, looters = 0;
        float panicSum = 0f;

        float velLerp = Math.Clamp(dtSec * 6.5f, 0.08f, 1f);
        float headingLerp = Math.Clamp(dtSec * 7.5f, 0.08f, 1f);

        for (int i = 0; i < Agents.Count; i++)
        {
            var npc = Agents[i];
            if (!npc.IsAlive) continue;
            alive++;
            if (npc.HasEscapedRegion)
            {
                // 已乘应急直升机成功脱离灾难地，保持静默安全状态
                npc.VelX = 0f;
                npc.VelZ = 0f;
                npc.Panic = MathF.Max(0f, npc.Panic - 0.12f * dtSec);
                continue;
            }
            if (npc.IsBoardedEvacAircraft)
            {
                // 已登机在停机坪舱内等待起飞：坐标锚定停机坪，跳过地面步行/推挤，仍可与周边同伴交互与接收托付手记
                npc.X = Helipad.X;
                npc.Z = Helipad.Z;
                npc.VelX = 0f;
                npc.VelZ = 0f;
                npc.VehicleId = null;
                continue;
            }
            if (npc.ShelteredInId is int insideShId && insideShId >= 0 && insideShId < BuiltShelters.Count && BuiltShelters[insideShId].IsOperational)
            {
                // 已进入完好地堡内部空间：人稳守在地堡里面，不再走到外面乱跑，直到地堡耐久耗尽坍塌才撤出！
                var insideSh = BuiltShelters[insideShId];
                npc.X = insideSh.X;
                npc.Z = insideSh.Z;
                npc.VelX = 0f;
                npc.VelZ = 0f;
                npc.VehicleId = null;
                npc.WalkEdgeId = -1;
                npc.CurrentAction = ActionType.FortifyShelter;
                npc.Panic = MathF.Max(0f, npc.Panic - 0.06f * dtSec);
                panicSum += npc.Panic;
                continue;
            }
            panicSum += npc.Panic;
            if (npc.CurrentAction == ActionType.LootSupplies) looters++;

            // 尚未进入安全区的撤离者尝试在路边就近搭车（18m 内，仅限有油正常车辆，且车行方向不能与 AI 明确选定的逃离方向相悖！）
            if (!npc.InSafeZone && npc.VehicleId == null && (npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger))
            {
                bool hasExplicitGoal = false;
                float gdx = 0f, gdz = 0f;
                if (npc.MovePlan is { Mode: MoveMode.GotoLandmark } mp && TryResolveLandmarkPoint(mp.Landmark, out float gx, out float gz))
                {
                    gdx = gx - npc.X; gdz = gz - npc.Z; hasExplicitGoal = true;
                }
                else if (npc.MovePlan is { Mode: MoveMode.GotoPoint } mp2 && mp2.TargetX.HasValue && mp2.TargetZ.HasValue)
                {
                    gdx = mp2.TargetX.Value - npc.X; gdz = mp2.TargetZ.Value - npc.Z; hasExplicitGoal = true;
                }
                else if (npc.AiTargetIntent is "south_gate" or "east_suburb" or "west_suburb" && TryResolveLandmarkPoint(npc.AiTargetIntent, out float ex, out float ez))
                {
                    gdx = ex - npc.X; gdz = ez - npc.Z; hasExplicitGoal = true;
                }

                float gLen = hasExplicitGoal ? MathF.Sqrt(gdx * gdx + gdz * gdz) : 0f;
                bool blockNorthOnlyCar = hasExplicitGoal && gLen > 5f && (gdz / gLen) > -0.25f;

                for (int vIdx = 0; vIdx < Vehicles.Count; vIdx++)
                {
                    var v = Vehicles[vIdx];
                    if (v.IsAbandoned || v.IsDestroyed || v.OutOfFuel || v.Fuel <= 3f || v.PassengerIds.Count >= v.Capacity) continue;
                    float d2 = (v.X - npc.X) * (v.X - npc.X) + (v.Z - npc.Z) * (v.Z - npc.Z);
                    if (d2 >= 324f) continue;

                    // 若市民明确要去南/东/西出口，绝不被默认北撤车辆强行拐走；仅在车头方向与目标一致时搭顺风车
                    if (blockNorthOnlyCar)
                    {
                        float dot = (v.HeadingX * (gdx / gLen)) + (v.HeadingZ * (gdz / gLen));
                        if (dot < 0.45f) continue;
                    }

                    v.PassengerIds.Add(npc.Id);
                    npc.VehicleId = v.Id;
                    v.IsEvacuating = true;
                    break;
                }
            }

            if (npc.VehicleId == null)
            {
                float speedMps = npc.CurrentAction switch
                {
                    ActionType.FleeDanger     => 4.55f,
                    ActionType.Evacuate       => 2.85f,
                    ActionType.HoardSupplies  => 2.15f,
                    ActionType.LootSupplies   => 2.35f,
                    ActionType.FortifyShelter => 0.0f,
                    _                         => 1.45f
                };
                speedMps *= npc.MoveSpeedMultiplier;
                if (npc.LegacyActionLockTimer > 0f)
                {
                    npc.LegacyActionLockTimer = MathF.Max(0f, npc.LegacyActionLockTimer - dtSec);
                    speedMps = 0f;
                }
                if (npc.IsTrapped || npc.IsShockFrozen)
                    speedMps = 0f;
                else if (npc.IsBleeding)
                    speedMps *= 0.65f;
                // 真实生理效应：彻底断粮后因低血糖与脱水导致体力明显衰弱、移速降至 62%，而非短时间内凭空暴毙
                if (npc.SuppliesDays <= 0.001f)
                    speedMps *= 0.62f;

                float desiredVx = 0f, desiredVz = 0f;
                // 诚实感官反射：同时感知火焰、原创异变毒雾/极温/辐射、病原体与近身僵尸，修复对非火灾原创灾难失明的 Bug
                float localHazard = Grid.SampleHazardAt(npc.X, npc.Z);
                float aheadHazard = Grid.SampleHazardAt(npc.X + npc.HeadingX * 10f, npc.Z + npc.HeadingZ * 10f);
                bool zombieClose = TryGetNearestZombieEscape(npc.X, npc.Z, out float zEscX, out float zEscZ);
                bool immediateDanger = localHazard > 0.20f || aheadHazard > 0.28f || zombieClose;

                bool holdByPlan = npc.MovePlan is { Mode: MoveMode.Hold };
                if (npc.LegacyActionLockTimer > 0f || npc.IsTrapped || npc.IsShockFrozen)
                {
                    // 正在刻录/封存文明遗物（真实承担暂停移动逃生的机会成本），或被废墟压困/急性惊恐僵直
                    desiredVx = 0f;
                    desiredVz = 0f;
                }
                else if ((npc.CurrentAction == ActionType.FortifyShelter || holdByPlan) && !immediateDanger)
                {
                    // 原地加固掩体或 AI 自主决定原地驻守，安静停留不抽动（近身遇险立刻避险）
                    desiredVx = 0f;
                    desiredVz = 0f;
                }
                else if (TryComputeDirectAutonomousMove(npc, speedMps, immediateDanger, out float autoVx, out float autoVz))
                {
                    // AI 自主选择抄近道（shortcut_offroad）或抵达自由坐标/目标人物 28m 内精准走位！
                    desiredVx = autoVx;
                    desiredVz = autoVz;
                    npc.WalkEdgeId = -1;
                }
                else if (immediateDanger)
                {
                    // 行人灵活优势：一旦物理危险（火焰/毒雾/异变场/尸群）就在身边，果断脱离当前道路跨空地切往安全方向！
                    float fleeSpeed = MathF.Max(speedMps, 4.45f * npc.MoveSpeedMultiplier * (npc.SuppliesDays <= 0.001f ? 0.62f : 1.0f));
                    if (npc.InSafeZone)
                    {
                        float bestX = npc.X, bestZ = npc.Z, lowestH = localHazard;
                        for (int dir = 0; dir < 8; dir++)
                        {
                            float ang = dir * MathF.PI * 0.25f;
                            float probeX = Math.Clamp(npc.X + MathF.Cos(ang) * 42f, -half * 0.92f, half * 0.92f);
                            float probeZ = Math.Clamp(npc.Z + MathF.Sin(ang) * 42f, -half * 0.92f, safeZoneZ + 10f);
                            float ph = Grid.SampleHazardAt(probeX, probeZ);
                            if (ph < lowestH) { lowestH = ph; bestX = probeX; bestZ = probeZ; }
                        }
                        float edx = bestX - npc.X, edz = bestZ - npc.Z;
                        float ed = MathF.Sqrt(edx * edx + edz * edz);
                        float fx = ed > 1f ? edx / ed : 0f;
                        float fz = ed > 1f ? edz / ed : 0f;
                        if (zombieClose) { fx += zEscX * 1.4f; fz += zEscZ * 1.4f; }
                        float fl = MathF.Sqrt(fx * fx + fz * fz);
                        if (fl > 0.01f)
                        {
                            desiredVx = (fx / fl) * fleeSpeed;
                            desiredVz = (fz / fl) * fleeSpeed;
                            npc.TargetX = Math.Clamp(npc.X + (fx / fl) * 35f, -half * 0.92f, half * 0.92f);
                            npc.TargetZ = Math.Clamp(npc.Z + (fz / fl) * 35f, -half * 0.92f, safeZoneZ + 8f);
                        }
                        npc.WalkEdgeId = -1;
                    }
                    else
                    {
                        var (fx, fz) = _evacFlowField.SampleDirection(npc.X, npc.Z);
                        if (zombieClose) { fx = fx * 0.45f + zEscX * 1.1f; fz = fz * 0.45f + zEscZ * 1.1f; }
                        float fl = MathF.Sqrt(fx * fx + fz * fz);
                        if (fl > 0.01f)
                        {
                            desiredVx = (fx / fl) * fleeSpeed;
                            desiredVz = (fz / fl) * fleeSpeed;
                        }
                        // 主动脱离原道路，脱险后自动就近切入另一条安全道路的人行道
                        npc.WalkEdgeId = -1;
                    }
                }
                else if (npc.InSafeZone)
                {
                    // 已抵达北山安全区：缓步走到自己的营地落脚点后安静停留
                    float dx = npc.TargetX - npc.X;
                    float dz = npc.TargetZ - npc.Z;
                    float dist = MathF.Sqrt(dx * dx + dz * dz);
                    if (dist > 3.0f)
                    {
                        float arriveSpeed = MathF.Min(1.3f, dist * 0.4f);
                        desiredVx = (dx / dist) * arriveSpeed;
                        desiredVz = (dz / dist) * arriveSpeed;
                    }
                }
                else
                {
                    // 默认秩序模式：严格沿真实道路右侧人行道行进；刚从危险跨路脱险时优先吸附至附近无火道路
                    if (npc.WalkEdgeId < 0 || npc.WalkEdgeId >= Roads.Edges.Count)
                    {
                        npc.WalkEdgeId = FindSafeNearestWalkEdge(npc.X, npc.Z);
                        npc.WalkProgress = 0.25f;
                    }

                    var wEdge = Roads.Edges[npc.WalkEdgeId];
                    float edgeLen = MathF.Max(1f, wEdge.LengthMeters);
                    npc.WalkProgress += (speedMps * dtSec) / edgeLen;

                    if (npc.WalkProgress >= 1f)
                    {
                        int arrived = wEdge.ToNodeId;
                        var nb = Roads.Nodes[arrived];

                        if (nb.IsSafeZoneExit && (npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger))
                        {
                            // 抵达北山营地：分配个人散开落脚点避免扎堆撞击
                            npc.TargetX = nb.X + (float)(_rng.NextDouble() * 2 - 1) * 26f;
                            npc.TargetZ = nb.Z - 6f - (float)_rng.NextDouble() * 18f;
                            npc.InSafeZone = true;
                        }
                        else
                        {
                            int nextEdge = SelectNextWalkEdge(npc, arrived, wEdge.FromNodeId);
                            if (nextEdge >= 0)
                            {
                                npc.WalkPrevNodeId = arrived;
                                npc.WalkEdgeId = nextEdge;
                                npc.WalkProgress = 0.02f;
                            }
                            else
                            {
                                npc.WalkProgress = 0.98f;
                            }
                        }
                    }

                    if (!npc.InSafeZone)
                    {
                        var (targetX, targetZ, _, _) = Roads.SampleSidewalkPose(npc.WalkEdgeId, npc.WalkProgress, npc.WalkLateralOffset);
                        float dx = targetX - npc.X;
                        float dz = targetZ - npc.Z;
                        float dist = MathF.Sqrt(dx * dx + dz * dz);
                        if (dist > 0.25f)
                        {
                            // 平滑追踪人行道前导点（限制最大速度，丝毫不瞬间拉扯）
                            float trackSpeed = MathF.Min(speedMps * 1.15f, dist * 3.5f);
                            desiredVx = (dx / dist) * trackSpeed;
                            desiredVz = (dz / dist) * trackSpeed;
                        }
                    }
                }

                // 轻柔右手礼让避碰（仅在行走时对 1.3m 内极近行人施加温和侧向滑移，绝不硬弹造成反复撞击抽动）
                float desSpeedSq = desiredVx * desiredVx + desiredVz * desiredVz;
                if (desSpeedSq > 0.04f)
                {
                    _spatial.QueryRadius(npc, 1.35f, _neighborBuf);
                    int checkCount = Math.Min(3, _neighborBuf.Count);
                    float steerX = 0f, steerZ = 0f;
                    for (int s = 0; s < checkCount; s++)
                    {
                        var other = _neighborBuf[s];
                        if (other.VehicleId != null) continue;
                        float rx = npc.X - other.X;
                        float rz = npc.Z - other.Z;
                        float d2 = rx * rx + rz * rz;
                        if (d2 > 0.002f && d2 < 1.82f)
                        {
                            float d = MathF.Sqrt(d2);
                            float w = (1.35f - d) / 1.35f; // 平滑线性衰减，不突变
                            float nx = rx / d;
                            float nz = rz / d;
                            // 结合温和径向分离 + 右手侧向礼让切向 (-nz, nx)，彻底杜绝迎面顶牛死锁抽动
                            steerX += (nx * 0.45f - nz * 0.35f) * w;
                            steerZ += (nz * 0.45f + nx * 0.35f) * w;
                        }
                    }
                    desiredVx += steerX * 0.9f;
                    desiredVz += steerZ * 0.9f;
                }

                // 速度低通阻尼滤波（物理惯性平滑，从根源消灭锯齿抖动）
                npc.VelX += (desiredVx - npc.VelX) * velLerp;
                npc.VelZ += (desiredVz - npc.VelZ) * velLerp;

                float curSpeed = MathF.Sqrt(npc.VelX * npc.VelX + npc.VelZ * npc.VelZ);
                if (curSpeed > 0.03f)
                {
                    float nextX = Math.Clamp(npc.X + npc.VelX * dtSec, -half * 0.96f, half * 0.96f);
                    float nextZ = Math.Clamp(npc.Z + npc.VelZ * dtSec, -half * 0.96f, half * 0.96f);
                    (npc.X, npc.Z) = Layout.PushOutOfBuildings(nextX, nextZ, radius: 0.7f);

                    // 只有速度超过阈值（>0.35 m/s）时才平滑旋转朝向，停步或微调时绝不抽搐转圈
                    if (curSpeed > 0.35f)
                    {
                        float targetHx = npc.VelX / curSpeed;
                        float targetHz = npc.VelZ / curSpeed;
                        float hx = npc.HeadingX + (targetHx - npc.HeadingX) * headingLerp;
                        float hz = npc.HeadingZ + (targetHz - npc.HeadingZ) * headingLerp;
                        float hLen = MathF.Sqrt(hx * hx + hz * hz);
                        if (hLen > 0.001f)
                        {
                            npc.HeadingX = hx / hLen;
                            npc.HeadingZ = hz / hLen;
                        }
                    }
                }
            }

            npc.InSafeZone = npc.Z <= safeZoneZ;
            if (npc.InSafeZone && !_loggedFirstSafeArrival)
            {
                _loggedFirstSafeArrival = true;
                RecordTimelineStep("安全区", $"{npc.Occupation}{npc.Name}率先抵达北山避难高地");
            }

            // 城市抗灾资料馆自主研读：严格只读世界内 CivilizationRelicBank 已入库的真实传世遗物（彻底切断上帝战报通道！）
            if (npc.VehicleId == null && RelicBank != null && RelicBank.CatalogedCount > 0 &&
                (!npc.HasStudiedArchive ||
                 (!string.IsNullOrWhiteSpace(npc.RequestedStudyCaseCode) &&
                  !string.Equals(npc.RequestedStudyCaseCode, npc.StudiedArchiveCode, StringComparison.OrdinalIgnoreCase))))
            {
                TryStudyAtArchiveLibrary(npc);
            }

            if (SocialChaosLevel > 0.52f && npc.Panic > 0.72f && !npc.InSafeZone && _rng.NextDouble() < 0.0008 * SocialChaosLevel * dtSec)
            {
                npc.Health -= npc.ScaleIncomingDamage(0.25f);
                if (npc.Health <= 0f)
                {
                    npc.Health = 0f;
                    npc.CurrentAction = ActionType.Dead;
                    npc.CauseOfDeath = DeathCause.ChaosTrample;
                    npc.PushMemory(ElapsedSimHours, "在恐慌撤离踩踏中遇难", 1f);
                }
            }
        }

        float avgPanic = alive > 0 ? panicSum / alive : 0f;
        SocialChaosLevel = Math.Clamp(avgPanic * 0.65f + (looters / MathF.Max(1f, alive)) * 1.4f, 0f, 1f);
    }

    private bool TryGetNearestZombieEscape(float x, float z, out float escX, out float escZ)
    {
        escX = 0f;
        escZ = 0f;
        if (_aliveZombieIndices.Count == 0) return false;

        const float threatR2 = 16f * 16f;
        float nearestD2 = threatR2;
        float rx = 0f, rz = 0f;

        for (int i = 0; i < _aliveZombieIndices.Count; i++)
        {
            var zom = Agents[_aliveZombieIndices[i]];
            if (!zom.IsZombie) continue;
            float dx = x - zom.X;
            float dz = z - zom.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 < nearestD2 && d2 > 0.01f)
            {
                nearestD2 = d2;
                rx = dx;
                rz = dz;
            }
        }

        if (nearestD2 >= threatR2) return false;
        float d = MathF.Sqrt(nearestD2);
        escX = rx / d;
        escZ = rz / d;
        return true;
    }

    private int FindSafeNearestWalkEdge(float x, float z)
    {
        int bestSafe = -1;
        float bestSafeD2 = float.MaxValue;
        for (int i = 0; i < Roads.Edges.Count; i++)
        {
            if (SampleEdgeFire(i) > 0.22f) continue;
            var e = Roads.Edges[i];
            var na = Roads.Nodes[e.FromNodeId];
            var nb = Roads.Nodes[e.ToNodeId];
            float mx = (na.X + nb.X) * 0.5f;
            float mz = (na.Z + nb.Z) * 0.5f;
            float d2 = (mx - x) * (mx - x) + (mz - z) * (mz - z);
            if (d2 < bestSafeD2)
            {
                bestSafeD2 = d2;
                bestSafe = i;
            }
        }
        return bestSafe >= 0 ? bestSafe : Roads.FindNearestEdgeId(x, z, allowOffRoad: true);
    }

    private int SelectNextWalkEdge(NPCAgent npc, int currentNode, int prevNode)
    {
        // 0. 优先严格执行 AI 自主规划的自由路线与目的地（MovePlan）
        if (npc.MovePlan is AutonomousMovePlan plan && plan.Mode != MoveMode.None)
        {
            bool preferSafe = plan.Style == RouteStyle.DetourSafe;
            if (plan.Mode == MoveMode.GotoNpc && plan.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && Agents[tid].IsAlive)
            {
                int e = PickEdgeTowardPoint(currentNode, prevNode, Agents[tid].X, Agents[tid].Z, avoidHazard: preferSafe);
                if (e >= 0) return e;
            }
            else if (plan.Mode == MoveMode.GotoPoint && plan.TargetX.HasValue && plan.TargetZ.HasValue)
            {
                int e = PickEdgeTowardPoint(currentNode, prevNode, plan.TargetX.Value, plan.TargetZ.Value, avoidHazard: preferSafe);
                if (e >= 0) return e;
            }
            else if (plan.Mode == MoveMode.GotoLandmark && TryResolveLandmarkPoint(plan.Landmark, out float lx, out float lz))
            {
                if (plan.Landmark.Equals("north_camp", StringComparison.OrdinalIgnoreCase))
                {
                    int evacE = Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
                    if (evacE >= 0) return evacE;
                }
                int e = PickEdgeTowardPoint(currentNode, prevNode, lx, lz, avoidHazard: preferSafe);
                if (e >= 0) return e;
            }
            else if (plan.Mode == MoveMode.Evade)
            {
                // 动态评估四向出城口与已建防空洞安全度，绝不死板硬往北山跑！
                var (safeX, safeZ) = FindSafestEscapeTarget(npc.X, npc.Z);
                int e = PickEdgeTowardPoint(currentNode, prevNode, safeX, safeZ, avoidHazard: true);
                if (e >= 0) return e;
                int evacE = Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
                if (evacE >= 0) return evacE;
            }
        }

        // 支持 AI 亲定的精细目的地意图：rally_crowd（KOL 主动巡游前往未站队散人最密集区演讲拉人！）
        if (npc.AiTargetIntent == "rally_crowd" || (npc.IsKol && npc.CurrentAction == ActionType.HelpOthers && RemainingCountdownHours > 3f))
        {
            float sumX = 0f, sumZ = 0f;
            int cnt = 0;
            for (int i = 0; i < Agents.Count; i++)
            {
                var a = Agents[i];
                if (!a.IsAlive || a.IsKol || a.FollowingKolId != null || a.InSafeZone) continue;
                sumX += a.X;
                sumZ += a.Z;
                cnt++;
            }
            if (cnt > 0)
            {
                int crowdEdge = PickEdgeTowardPoint(currentNode, prevNode, sumX / cnt, sumZ / cnt);
                if (crowdEdge >= 0) return crowdEdge;
            }
        }
        else if (npc.AiTargetIntent == "follow_kol" && npc.FollowingKolId is int fKid && fKid >= 0 && fKid < Agents.Count && Agents[fKid].IsAlive)
        {
            var leader = Agents[fKid];
            // 领袖开始北撤或已经抵达安全区时，跟随者优先沿北山通道同步突围，避免留在原地挨打！
            if (leader.InSafeZone || leader.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger)
            {
                int evacEdge = Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
                if (evacEdge >= 0) return evacEdge;
            }
            int kolEdge = PickEdgeTowardPoint(currentNode, prevNode, leader.X, leader.Z);
            if (kolEdge >= 0) return kolEdge;
        }
        else if (npc.AiTargetIntent == "library")
        {
            int libEdge = PickEdgeTowardPoint(currentNode, prevNode, Layout.LibraryPoint.X, Layout.LibraryPoint.Z);
            if (libEdge >= 0) return libEdge;
        }
        else if (npc.AiTargetIntent == "hospital")
        {
            int hospEdge = PickEdgeTowardPoint(currentNode, prevNode, Layout.HospitalPoint.X, Layout.HospitalPoint.Z);
            if (hospEdge >= 0) return hospEdge;
        }

        if (npc.AiTargetIntent == "north_camp")
        {
            int evacEdge = Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
            if (evacEdge >= 0) return evacEdge;
        }
        else if (npc.AiTargetIntent is "south_gate" or "east_suburb" or "west_suburb" && TryResolveLandmarkPoint(npc.AiTargetIntent, out float exX, out float exZ))
        {
            int exitEdge = PickEdgeTowardPoint(currentNode, prevNode, exX, exZ, avoidHazard: true);
            if (exitEdge >= 0) return exitEdge;
        }
        else if (npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger)
        {
            // 未锁定北山时：智能评估全城五方位灾情与已建完好掩体，优先朝真正无灾方向突围或就近入洞！
            var (safeX, safeZ) = FindSafestEscapeTarget(npc.X, npc.Z);
            if (safeZ <= Layout.SafeZoneZ + 12f)
            {
                int evacEdge = Roads.GetEvacuationNextEdge(currentNode, allowOffRoad: true);
                if (evacEdge >= 0) return evacEdge;
            }
            int dynEdge = PickEdgeTowardPoint(currentNode, prevNode, safeX, safeZ, avoidHazard: true);
            if (dynEdge >= 0) return dynEdge;
        }

        if (npc.CurrentAction is ActionType.HoardSupplies or ActionType.LootSupplies || npc.AiTargetIntent == "supermarket")
        {
            int supEdge = PickEdgeTowardPoint(currentNode, prevNode, Layout.SupermarketPoint.X, Layout.SupermarketPoint.Z);
            if (supEdge >= 0) return supEdge;
        }

        // 日常生活 / 社区互助：沿城市街道人行道自然漫步巡游
        return Roads.PickCruiseNextEdge(currentNode, prevNode, allowOffRoad: false, _rng);
    }

    private int PickEdgeTowardPoint(int currentNode, int prevNode, float tx, float tz, bool avoidHazard = false)
    {
        var outs = Roads.Nodes[currentNode].OutgoingEdgeIds;
        int bestEdge = -1;
        float bestScore = float.MaxValue;
        for (int i = 0; i < outs.Count; i++)
        {
            var e = Roads.Edges[outs[i]];
            if (e.ToNodeId == prevNode && outs.Count > 1) continue;
            var nb = Roads.Nodes[e.ToNodeId];
            float dx = nb.X - tx;
            float dz = nb.Z - tz;
            float d2 = dx * dx + dz * dz;
            // 安全绕行模式：对有火焰/高危路段施加高昂代价惩罚，自动切向安全支路
            float hazardPenalty = avoidHazard ? SampleEdgeFire(e.Id) * 28000f : 0f;
            float score = d2 + hazardPenalty;
            if (score < bestScore) { bestScore = score; bestEdge = e.Id; }
        }
        return bestEdge;
    }

    private bool TryResolveLandmarkPoint(string landmark, out float x, out float z)
    {
        // 严格与 StepSheltersAndRegionalEscape 的 borderThreshold = 0.93 * half 及四向窄走廊闸口对齐（落在 0.95 * half，确保真正选出口者准确跨线、普通北山避难者绝不误脱离）
        float half = Config.MapSizeMeters * 0.5f;
        switch ((landmark ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "library":
            case "center":
                x = Layout.LibraryPoint.X; z = Layout.LibraryPoint.Z; return true;
            case "hospital":
                x = Layout.HospitalPoint.X; z = Layout.HospitalPoint.Z; return true;
            case "supermarket":
                x = Layout.SupermarketPoint.X; z = Layout.SupermarketPoint.Z; return true;
            case "helipad":
                x = Helipad.X; z = Helipad.Z; return true;
            case "north_camp":
                x = 0f; z = Layout.SafeZoneZ - 24f; return true;
            case "south_gate":
                x = 0f; z = half * 0.85f; return true;
            case "east_suburb":
                x = half * 0.85f; z = Layout.UrbanCenterZ; return true;
            case "west_suburb":
                x = -half * 0.85f; z = Layout.UrbanCenterZ; return true;
            default:
                x = 0f; z = 0f; return false;
        }
    }

    /// <summary>
    /// 实时评估全城 5 方位（北/南/东/西/中）当前灾情强度，帮助独立 AI 灵活决策“往哪边逃离”或“在哪自建防空洞”
    /// </summary>
    public string BuildSectorHazardBrief()
    {
        float half = Config.MapSizeMeters * 0.5f;
        float SampleSector(float cx, float cz)
        {
            float sum = 0f;
            float peak = 0f;
            int cnt = 0;
            float span = half * 0.24f;
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    float px = Math.Clamp(cx + dx * span, -half * 0.92f, half * 0.92f);
                    float pz = Math.Clamp(cz + dz * span, -half * 0.92f, half * 0.92f);
                    float h = Grid.SampleHazardAt(px, pz);
                    sum += h;
                    if (h > peak) peak = h;
                    cnt++;
                }
            }
            return Math.Clamp(peak * 0.65f + (sum / Math.Max(1, cnt)) * 0.35f, 0f, 1f);
        }

        string Fmt(string dir, float h)
        {
            int pct = (int)MathF.Round(h * 100f);
            string tag = h >= 0.55f ? "高危" : (h >= 0.22f ? "中危" : "安全");
            return $"{dir}:{tag}{pct}%";
        }

        float hN = SampleSector(0f, -half * 0.68f);
        float hS = SampleSector(0f, half * 0.72f);
        float hE = SampleSector(half * 0.72f, Layout.UrbanCenterZ);
        float hW = SampleSector(-half * 0.72f, Layout.UrbanCenterZ);
        float hC = SampleSector(0f, Layout.UrbanCenterZ);
        string windSuffix = Grid.WindInitialized ? $" | 风场:{Grid.GetWindBrief()}" : string.Empty;
        return $"{Fmt("北", hN)} {Fmt("南", hS)} {Fmt("东", hE)} {Fmt("西", hW)} {Fmt("中", hC)}{windSuffix}";
    }

    /// <summary>
    /// 综合评估北/南/东/西四向逃生出口与全城完好有空位的自建掩体，返回当前真正风险最低的避险/逃离目标坐标
    /// </summary>
    public (float X, float Z) FindSafestEscapeTarget(float fromX, float fromZ)
    {
        float half = Config.MapSizeMeters * 0.5f;
        (float X, float Z, float BaseBias)[] exits =
        {
            (0f, -half * 0.86f, 0.0f),                   // 北山通道
            (0f, half * 0.88f, 0.03f),                   // 南城高速出口
            (half * 0.86f, Layout.UrbanCenterZ, 0.04f),  // 东郊公路出口
            (-half * 0.86f, Layout.UrbanCenterZ, 0.04f)  // 西郊乡道出口
        };

        float bestScore = float.MaxValue;
        float bestX = exits[0].X, bestZ = exits[0].Z;

        for (int i = 0; i < exits.Length; i++)
        {
            var ex = exits[i];
            float hEnd = Grid.SampleHazardAt(ex.X, ex.Z);
            float hMid = Grid.SampleHazardAt((fromX + ex.X) * 0.5f, (fromZ + ex.Z) * 0.5f);
            float distNorm = MathF.Sqrt((ex.X - fromX) * (ex.X - fromX) + (ex.Z - fromZ) * (ex.Z - fromZ)) / MathF.Max(100f, Config.MapSizeMeters);
            float score = hEnd * 2.6f + hMid * 1.1f + distNorm * 0.55f + ex.BaseBias;
            if (score < bestScore)
            {
                bestScore = score;
                bestX = ex.X;
                bestZ = ex.Z;
            }
        }

        // 若附近存在完好且仍有余位的自建防空洞/庇护所，且其当前防护后风险更低，亦可优先就近投奔避险
        for (int i = 0; i < BuiltShelters.Count; i++)
        {
            var sh = BuiltShelters[i];
            if (!sh.IsOperational || sh.OccupantCount >= sh.Capacity) continue;
            float distNorm = MathF.Sqrt((sh.X - fromX) * (sh.X - fromX) + (sh.Z - fromZ) * (sh.Z - fromZ)) / MathF.Max(100f, Config.MapSizeMeters);
            float rawH = Grid.SampleHazardAt(sh.X, sh.Z);
            float effectiveRisk = rawH * (1f - sh.ProtectionLevel * 0.80f) + distNorm * 0.45f;
            if (effectiveRisk < bestScore)
            {
                bestScore = effectiveRisk;
                bestX = sh.X;
                bestZ = sh.Z;
            }
        }

        return (bestX, bestZ);
    }

    /// <summary>
    /// 每步更新自建防空洞/地堡的真实承压损耗、内部驻守机制（人真正进入地堡内部，只有地堡耐久耗尽坍塌才撤出！）、
    /// 5 维物理减伤与公共储粮配给，以及停机坪直升机状态。
    /// </summary>
    private void StepSheltersAndRegionalEscape(float dtSec, float dtHours)
    {
        float half = Config.MapSizeMeters * 0.48f;

        // 1. 先清理本帧物理减伤缓存（注意：不再每帧清空 ShelteredInId！已进入完好地堡的人保持留在内部，仅当地堡耐久归零坍塌时才疏散出来！）
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            a.ActiveShelterFireMitigation = 0f;
            a.ActiveShelterBlastMitigation = 0f;
            a.ActiveShelterBioMitigation = 0f;
            a.ActiveShelterThermalMitigation = 0f;
            a.ActiveShelterZombieMitigation = 0f;
            if (!a.IsAlive || a.HasEscapedRegion || a.IsBoardedEvacAircraft)
                a.ShelteredInId = null;
        }

        for (int s = 0; s < BuiltShelters.Count; s++)
        {
            var sh = BuiltShelters[s];
            sh.OccupantCount = 0;

            if (!sh.IsOperational)
            {
                EvacuateCollapsedShelterOccupants(sh, half);
                continue;
            }

            // 处于灾场中的地堡替里面的人扛下灾害，结构耐久真实磨损（无工具/人力维护会被打穿坍塌）
            float localFire = Grid.FireIntensity[Grid.ToCellIndex(sh.X, sh.Z)];
            float localAnom = Grid.AnomalyHazard[Grid.ToCellIndex(sh.X, sh.Z)];
            float stress = MathF.Max(localFire * (sh.Kind == ShelterKind.FirebreakFort ? 0.45f : 0.85f),
                                     localAnom * (sh.Kind == ShelterKind.Bunker ? 0.55f : 0.78f));
            if (stress > 0.18f)
            {
                sh.Integrity = MathF.Max(0f, sh.Integrity - stress * 0.0042f * dtSec);
                if (!sh.IsOperational)
                {
                    int evacuated = EvacuateCollapsedShelterOccupants(sh, half);
                    RecordTimelineStep("地堡垮塌", $"【{sh.Name}】耐久耗尽坍塌，内部 {evacuated} 名避难者被迫撤出");
                    PushWorldFeedEvent(
                        WorldFeedKind.Conflict,
                        "skull_danger",
                        $"🏚️ 地堡垮塌：【{sh.Name}】结构耐久耗尽彻底坍塌，内部 {evacuated} 名避难者被迫撤出寻找新出路！",
                        sh.BuilderNpcId, sh.X, sh.Z);
                    Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                        NewsAlertSeverity.Warning,
                        $"🏚️ 防线失守：郊区地堡【{sh.Name}】耐久耗尽坍塌，{evacuated} 人被迫撤出！",
                        sh.X, sh.Z));
                    continue;
                }
            }

            float mFire = sh.GetMitigation(ShelterThreatChannel.Fire);
            float mBlast = sh.GetMitigation(ShelterThreatChannel.BlastKinetic);
            float mBio = sh.GetMitigation(ShelterThreatChannel.ToxicBio);
            float mTherm = sh.GetMitigation(ShelterThreatChannel.Thermal);
            float mZomb = sh.GetMitigation(ShelterThreatChannel.ZombieMelee);

            // 1A. 持续庇护已在堡内驻守的存活人员（只要地堡耐久未耗尽，人就稳待在内部空间里）
            for (int i = 0; i < Agents.Count; i++)
            {
                var a = Agents[i];
                if (!a.IsAlive || a.ShelteredInId != sh.Id) continue;
                if (sh.OccupantCount >= sh.Capacity)
                {
                    a.ShelteredInId = null;
                    continue;
                }
                ApplyInShelterProtectionAndFood(a, sh, mFire, mBlast, mBio, mTherm, mZomb);
            }

            // 1B. 吸纳新抵达地堡入口（<= 8.0m）且有意入堡避难的室外市民真正进入内部空间
            const float entryR2 = 8.0f * 8.0f;
            for (int i = 0; i < Agents.Count && sh.OccupantCount < sh.Capacity; i++)
            {
                var a = Agents[i];
                if (!a.IsAlive || a.HasEscapedRegion || a.IsBoardedEvacAircraft || a.ShelteredInId != null) continue;
                float dx = a.X - sh.X;
                float dz = a.Z - sh.Z;
                if (dx * dx + dz * dz > entryR2) continue;

                bool wantsShelter = a.CurrentAction is ActionType.FortifyShelter or ActionType.Evacuate or ActionType.FleeDanger
                    || RemainingCountdownHours <= 0f
                    || (a.MovePlan is { Mode: MoveMode.GotoPoint, TargetX: float tx, TargetZ: float tz }
                        && ((tx - sh.X) * (tx - sh.X) + (tz - sh.Z) * (tz - sh.Z) <= 10f * 10f));
                if (!wantsShelter) continue;

                if (a.VehicleId is int vid && vid >= 0 && vid < Vehicles.Count)
                {
                    Vehicles[vid].PassengerIds.Remove(a.Id);
                    a.VehicleId = null;
                }
                a.ShelteredInId = sh.Id;
                a.X = sh.X;
                a.Z = sh.Z;
                a.VelX = 0f;
                a.VelZ = 0f;
                a.WalkEdgeId = -1;
                a.CurrentAction = ActionType.FortifyShelter;
                a.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold, Reason = $"已进入【{sh.Name}】内部" };
                a.PushMemory(ElapsedSimHours, $"已进入郊区地堡【{sh.Name}】内部空间避险（耐久{sh.Integrity * 100:F0}%）", 0.92f);

                ApplyInShelterProtectionAndFood(a, sh, mFire, mBlast, mBio, mTherm, mZomb);
            }

            if (sh.OccupantCount > sh.PeakOccupants)
                sh.PeakOccupants = sh.OccupantCount;
        }

        // 2. 彻底取消四边自由跨线脱离，改为城郊固定停机坪 8 座应急直升机（唯一可彻底离城的特殊载具枢纽）
        StepEvacuationHelipad(dtSec, dtHours);

        int escapedNow = 0;
        for (int i = 0; i < Agents.Count; i++)
            if (Agents[i].IsAlive && Agents[i].HasEscapedRegion) escapedNow++;
        EscapedRegionCount = escapedNow;
    }

    private static void ApplyInShelterProtectionAndFood(
        NPCAgent a, BuiltShelter sh,
        float mFire, float mBlast, float mBio, float mTherm, float mZomb)
    {
        a.X = sh.X;
        a.Z = sh.Z;
        a.ActiveShelterFireMitigation = mFire;
        a.ActiveShelterBlastMitigation = mBlast;
        a.ActiveShelterBioMitigation = mBio;
        a.ActiveShelterThermalMitigation = mTherm;
        a.ActiveShelterZombieMitigation = mZomb;
        sh.OccupantCount++;

        // 地堡公共应急储粮池：个人断粮时自动分发，耗尽后防空洞内同样会饿死！
        if (a.SuppliesDays < 0.70f && sh.StoredFoodDays >= 0.55f)
        {
            float give = MathF.Min(0.85f, sh.StoredFoodDays);
            sh.StoredFoodDays -= give;
            a.SuppliesDays += give;
        }
    }

    /// <summary>
    /// 地堡耐久耗尽坍塌时，将所有仍留在内部的存活避难者强制撤出至废墟外围，重新寻找新避难所或逃生出路
    /// </summary>
    private int EvacuateCollapsedShelterOccupants(BuiltShelter sh, float halfBound)
    {
        int count = 0;
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (a.ShelteredInId != sh.Id) continue;

            a.ShelteredInId = null;
            if (!a.IsAlive) continue;

            float ang = count * 1.15f;
            float exitX = Math.Clamp(sh.X + MathF.Cos(ang) * 6.5f, -halfBound, halfBound);
            float exitZ = Math.Clamp(sh.Z + MathF.Sin(ang) * 6.5f, -halfBound, halfBound);
            (a.X, a.Z) = Layout.PushOutOfBuildings(exitX, exitZ, 1.0f);
            a.WalkEdgeId = -1;
            a.CurrentAction = ActionType.Evacuate;
            a.MovePlan = null;
            a.Panic = MathF.Min(1f, a.Panic + 0.35f);
            a.PushMemory(ElapsedSimHours, $"[地堡坍塌撤出] 【{sh.Name}】耐久耗尽坍塌，被迫离开地堡另寻生路！", 0.96f);
            count++;
        }
        return count;
    }

    /// <summary>
    /// 城郊固定停机坪应急直升机（8座 · 每局1架次）：
    /// - 必须有目的性地主动前往 helipad 才可加油检修与登机；
    /// - 防前期 1 人误飞：油满检毕后，仅在满员(8/8)或临爆(<=4h)/已灾爆/周边险情逼近时才启动 1.2h 预热倒计时；
    /// - 极端打击损毁时舱内乘客真实受伤并强制下机（不变成无敌掩体）；
    /// - 起飞成功标记全员 HasEscapedRegion = true，与跨代托付手记(entrusted_note)无缝联动。
    /// </summary>
    private void StepEvacuationHelipad(float dtSec, float dtHours)
    {
        if (!Helipad.IsOperational) return;

        // 0. 最后 5.0h 窗口开启播报：不再搞停在原地的无效投票，普通非关键市民可自发赶往停机坪协作检修、加满油并抢占 8 个座位；
        //    KOL 领袖与解题关键人物严禁乘机，必须坚守城中统筹与破局！
        bool crisisStillActive = CrisisPlan != null && !CrisisPlan.IsFullySolved && !CrisisPlan.FinalDeploymentActive;
        if (!Helipad.FinalWindowAnnounced && RemainingCountdownHours <= EvacuationHelipad.BoardingWindowCountdownHours && crisisStillActive)
        {
            Helipad.FinalWindowAnnounced = true;
            string openNotice = $"🚁 末日最后5小时：城郊停机坪开放自发抢修与抢座（仅{Helipad.Capacity}座，必须先完成检修并加满油才可登机！KOL与解题关键人物留城攻坚，仅普通市民可登机）！";
            RecordTimelineStep("停机坪开放", openNotice);
            PushWorldFeedEvent(WorldFeedKind.Milestone, "car_go", openNotice, -1, Helipad.X, Helipad.Z);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Warning, openNotice, Helipad.X, Helipad.Z));
        }

        // 1. 清理舱内已意外阵亡的乘客（以及若中途新当选 KOL / 成为核心解题者则立即下机坚守城市）
        for (int b = Helipad.BoardedNpcIds.Count - 1; b >= 0; b--)
        {
            int bid = Helipad.BoardedNpcIds[b];
            if (bid < 0 || bid >= Agents.Count || !Agents[bid].IsAlive || EvacuationHelipad.IsRestrictedFromBoarding(Agents[bid], crisisStillActive, out _))
            {
                if (bid >= 0 && bid < Agents.Count) Agents[bid].IsBoardedEvacAircraft = false;
                Helipad.BoardedNpcIds.RemoveAt(b);
            }
        }

        // 2. 采样停机坪网格实时灾场：重灾/强冲击会中止起飞并损毁机身
        int cellIdx = Grid.ToCellIndex(Helipad.X, Helipad.Z);
        float fireAtPad = Grid.FireIntensity[cellIdx];
        float localHazard = Grid.SampleHazardAt(Helipad.X, Helipad.Z);

        if (localHazard >= 0.35f || fireAtPad >= 0.35f)
        {
            // 重灾覆盖下中止起飞并承受真实物理损毁
            Helipad.Integrity = MathF.Max(0f, Helipad.Integrity - (localHazard * 0.035f + fireAtPad * 0.030f) * dtSec);
            if (Helipad.Integrity <= 0f)
            {
                DestroyEvacAircraft("强灾重创损毁");
                return;
            }
        }

        // 3. 扫描停机坪 22m 内有目的性主动前往 helipad 的存活市民：执行增量加油检修与登机排队
        const float interactR2 = 22f * 22f;
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.HasEscapedRegion || a.IsTrapped || a.IsShockFrozen) continue;

            float dx = a.X - Helipad.X;
            float dz = a.Z - Helipad.Z;
            if (dx * dx + dz * dz > interactR2) continue;

            bool explicitHelipadGoal =
                (a.MovePlan is { Mode: MoveMode.GotoLandmark } mp && mp.Landmark.Equals("helipad", StringComparison.OrdinalIgnoreCase))
                || a.AiTargetIntent.Equals("helipad", StringComparison.OrdinalIgnoreCase)
                || (a.MovePlan is { Mode: MoveMode.GotoPoint } gp && gp.TargetX.HasValue && gp.TargetZ.HasValue
                    && ((gp.TargetX.Value - Helipad.X) * (gp.TargetX.Value - Helipad.X) + (gp.TargetZ.Value - Helipad.Z) * (gp.TargetZ.Value - Helipad.Z) <= 28f * 28f))
                || (a.MovePlan is { Mode: MoveMode.GotoNpc, TargetNpcId: int tNpc } && tNpc >= 0 && tNpc < Agents.Count
                    && ((Agents[tNpc].X - Helipad.X) * (Agents[tNpc].X - Helipad.X) + (Agents[tNpc].Z - Helipad.Z) * (Agents[tNpc].Z - Helipad.Z) <= 24f * 24f));

            if (!explicitHelipadGoal) continue;

            // 3A. 增量加油与起飞前检修（支持多人协作累加，每人冷却 0.35h 防同帧刷满；必须先完成检修和加满油 100% 才允许任何人登机！）
            if (!Helipad.IsFuelAndCheckReady)
            {
                bool cooldownReady = !Helipad.LastRefuelSimHourByNpc.TryGetValue(a.Id, out float lastH) || (ElapsedSimHours - lastH >= 0.35f);
                if (cooldownReady)
                {
                    bool hasTechTool = a.EquippedTool != null && a.EquippedTool.Durability > 0.05f
                        && (a.EquippedTool.MobilityUtility >= 0.35f
                            || a.EquippedTool.Name.Contains("油", StringComparison.Ordinal)
                            || a.EquippedTool.Name.Contains("修", StringComparison.Ordinal)
                            || a.EquippedTool.Name.Contains("电", StringComparison.Ordinal)
                            || a.EquippedTool.Name.Contains("扳手", StringComparison.Ordinal)
                            || a.EquippedTool.Name.Contains("钳", StringComparison.Ordinal));
                    bool canInspect = EvacuationHelipad.CanInspectAircraft(a);

                    if (canInspect)
                    {
                        float prevFuel = Helipad.FuelPercent;
                        bool prevInsp = Helipad.IsInspected;
                        Helipad.FuelPercent = MathF.Min(100f, Helipad.FuelPercent + 35f);
                        Helipad.IsInspected = true;
                        Helipad.LastRefuelSimHourByNpc[a.Id] = ElapsedSimHours;
                        if (hasTechTool && a.EquippedTool != null)
                        {
                            a.EquippedTool.Durability = MathF.Max(0f, a.EquippedTool.Durability - 0.14f);
                            a.ToolSavesCount++;
                        }
                        string tag = $"{a.Occupation}{a.Name}";
                        if (!Helipad.Contributors.Contains(tag)) Helipad.Contributors.Add(tag);
                        a.PushMemory(ElapsedSimHours, $"在停机坪为应急直升机补油并完成检修（油量 {Helipad.FuelPercent:F0}%）", 0.94f);
                        if (Helipad.FuelPercent > prevFuel || !prevInsp)
                        {
                            PushWorldFeedEvent(
                                WorldFeedKind.Milestone,
                                "craft_idea",
                                $"⛽ 停机坪整备：{a.Occupation}{a.Name} 为直升机补油检修（油量 {Helipad.FuelPercent:F0}% · 检修✓）！",
                                a.Id, Helipad.X, Helipad.Z);
                        }
                    }
                    else if (a.SuppliesDays >= 0.35f && (Helipad.FuelPercent < 100f || !Helipad.IsInspected))
                    {
                        a.SuppliesDays = MathF.Max(0f, a.SuppliesDays - 0.20f);
                        Helipad.FuelPercent = MathF.Min(100f, Helipad.FuelPercent + 22f);
                        Helipad.LastRefuelSimHourByNpc[a.Id] = ElapsedSimHours;
                        string tag = $"{a.Occupation}{a.Name}";
                        if (!Helipad.Contributors.Contains(tag)) Helipad.Contributors.Add(tag);

                        // 多位普通市民在坪合力将油加满至 100% 且 >= 2 人共同整备时，完成起飞前机械自检
                        bool selfCheckPassed = false;
                        if (!Helipad.IsInspected && Helipad.FuelPercent >= 100f && Helipad.Contributors.Count >= 2)
                        {
                            Helipad.IsInspected = true;
                            selfCheckPassed = true;
                        }

                        string checkTag = selfCheckPassed ? " · 合力检修✓" : string.Empty;
                        a.PushMemory(ElapsedSimHours, $"协助向停机坪应急直升机补油与整备（油量 {Helipad.FuelPercent:F0}%{checkTag}）", 0.88f);
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "craft_idea",
                            $"⛽ 协作整备：{a.Occupation}{a.Name} 协助为停机坪直升机补油整备（油量 {Helipad.FuelPercent:F0}%{checkTag}）！",
                            a.Id, Helipad.X, Helipad.Z);
                    }
                }
            }

            // 3B. 主动登机抢座：
            //   ① 必须先完成检修且油量满 100%（Helipad.IsFuelAndCheckReady）才能登机，严禁未修先坐；
            //   ② KOL 领袖与解题关键人物严禁乘机逃离，只有无关紧要的普通市民能抢占这 8 个座位！
            if (!a.IsBoardedEvacAircraft && !a.IsBleeding && Helipad.BoardedNpcIds.Count < Helipad.Capacity)
            {
                if (!Helipad.IsFuelAndCheckReady)
                {
                    if (a.Memories.Count == 0 || !a.Memories[0].Summary.Contains("须先完成检修与加油", StringComparison.Ordinal))
                        a.PushMemory(ElapsedSimHours, $"停机坪直升机油量仅{Helipad.FuelPercent:F0}%{(Helipad.IsInspected ? "" : "且未检修")}，须先完成检修与加油满格才能登机", 0.86f);
                    continue;
                }

                if (EvacuationHelipad.IsRestrictedFromBoarding(a, crisisStillActive, out string restrictReason))
                {
                    if (a.Memories.Count == 0 || !a.Memories[0].Summary.Contains("留城坚守", StringComparison.Ordinal))
                    {
                        a.PushMemory(ElapsedSimHours, $"[留城坚守] {restrictReason}", 0.90f);
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "salute_rally",
                            $"🛡️ 坚守职责：{a.Occupation}{a.Name} 属于核心人物（KOL/解题关键人），把机位留给普通市民，继续留城破局！",
                            a.Id, Helipad.X, Helipad.Z);
                    }
                    continue;
                }

                // 若乘车抵达停机坪，先下车脱离载具
                if (a.VehicleId is int vid && vid >= 0 && vid < Vehicles.Count)
                {
                    Vehicles[vid].PassengerIds.Remove(a.Id);
                    a.VehicleId = null;
                }
                a.IsBoardedEvacAircraft = true;
                a.ShelteredInId = null;
                a.X = Helipad.X;
                a.Z = Helipad.Z;
                a.VelX = 0f;
                a.VelZ = 0f;
                Helipad.BoardedNpcIds.Add(a.Id);

                a.PushMemory(ElapsedSimHours, $"已抢占城郊停机坪应急直升机座位（机位 {Helipad.BoardedNpcIds.Count}/{Helipad.Capacity}）等待起飞！", 0.96f);
                PushWorldFeedEvent(
                    WorldFeedKind.Milestone,
                    "car_go",
                    $"🚁 登机就位：{a.Occupation}{a.Name} 抢到应急直升机座位（机位 {Helipad.BoardedNpcIds.Count}/{Helipad.Capacity}）！",
                    a.Id, Helipad.X, Helipad.Z);
            }
        }

        // 4. 状态流转：油满且检修完成 -> ReadyBoarding
        if (Helipad.State == EvacAircraftState.StandbyRefueling && Helipad.IsFuelAndCheckReady)
        {
            Helipad.State = EvacAircraftState.ReadyBoarding;
            RecordTimelineStep("停机坪就绪", $"应急直升机油量满格且检修完成（当前机位 {Helipad.BoardedNpcIds.Count}/{Helipad.Capacity}）");
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "salute_rally",
                $"🚁 整备就绪：城郊停机坪直升机已加满油并检修完成（剩 {Helipad.SeatsRemaining} 座），满员或临爆(<=4h)即刻起飞！",
                -1, Helipad.X, Helipad.Z);
        }

        // 5. 防前期 1 人误飞护栏：仅在「满员 8/8」或「临爆 <= 4.0h / 已灾爆 / 周边灾场抬头 >= 0.18 且舱内 >= 1 人」时才启动 1.2h 预热倒计时！
        if (Helipad.State == EvacAircraftState.ReadyBoarding && localHazard < 0.35f && Helipad.BoardedNpcIds.Count >= 1)
        {
            bool isFull = Helipad.BoardedNpcIds.Count >= Helipad.Capacity;
            bool isUrgentWindow = RemainingCountdownHours <= EvacuationHelipad.EarlyLaunchCountdownThresholdHours || localHazard >= 0.18f;
            if (isFull || isUrgentWindow)
            {
                Helipad.State = EvacAircraftState.WarmingUp;
                Helipad.WarmupElapsedHours = 0f;
                string triggerReason = isFull ? "已满载8人" : (RemainingCountdownHours <= 0f ? "灾难已爆发" : "临近爆发窗口");
                string warn = $"🚁 旋翼启动：{triggerReason}，应急直升机进入 {Helipad.WarmupRequiredHours:F1}h 起飞预热倒计时（机位 {Helipad.BoardedNpcIds.Count}/{Helipad.Capacity}）！";
                RecordTimelineStep("引擎预热", warn);
                PushWorldFeedEvent(WorldFeedKind.Milestone, "car_go", warn, -1, Helipad.X, Helipad.Z);
                Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, warn, Helipad.X, Helipad.Z));
            }
        }

        // 6. 引擎预热推进与正式起飞脱离（恶劣重灾 >= 0.35 时暂停起飞）
        if (Helipad.State == EvacAircraftState.WarmingUp && localHazard < 0.35f && fireAtPad < 0.35f)
        {
            float speedMul = Helipad.BoardedNpcIds.Count >= Helipad.Capacity ? 1.25f : 1.0f;
            Helipad.WarmupElapsedHours += dtHours * speedMul;

            if (Helipad.WarmupElapsedHours >= Helipad.WarmupRequiredHours)
            {
                ExecuteEvacAircraftDeparture();
            }
        }
    }

    /// <summary>
    /// 应急直升机正式升空脱离城市：舱内乘客标记 HasEscapedRegion = true，同步打通 entrusted_note 完整归档，停机坪永久清空
    /// </summary>
    private void ExecuteEvacAircraftDeparture()
    {
        Helipad.State = EvacAircraftState.Departed;
        Helipad.DepartedNpcIds.Clear();

        var departedNames = new List<string>(Helipad.BoardedNpcIds.Count);
        for (int i = 0; i < Helipad.BoardedNpcIds.Count; i++)
        {
            int nid = Helipad.BoardedNpcIds[i];
            if (nid < 0 || nid >= Agents.Count) continue;
            var a = Agents[nid];
            if (!a.IsAlive) continue;

            a.IsBoardedEvacAircraft = false;
            a.HasEscapedRegion = true;
            a.EscapedDirectionLabel = "城郊停机坪·应急直升机";
            a.InSafeZone = true;
            a.VehicleId = null;
            a.VelX = 0f;
            a.VelZ = 0f;

            Helipad.DepartedNpcIds.Add(a.Id);
            departedNames.Add($"{a.Occupation}{a.Name}");
            a.PushMemory(ElapsedSimHours, "[乘机脱离] 随城郊应急直升机成功升空撤离受灾城市！", 0.99f);

            // 检查是否携带有留城者托付的手记（entrusted_note）：随乘机逃离者 100% 完好带出（终局直接完整入馆）
            for (int r = 0; r < CurrentRunCreatedRelics.Count; r++)
            {
                var relic = CurrentRunCreatedRelics[r];
                if (relic.CarrierType == RelicCarrierType.EntrustedNote && relic.EntrustedNpcId == a.Id)
                {
                    PushWorldFeedEvent(
                        WorldFeedKind.Milestone,
                        "salute_rally",
                        $"📜 火种带出：{a.Occupation}{a.Name} 携 {relic.AuthorRole}{relic.AuthorName} 托付手记乘直升机安全脱险，将完整入馆！",
                        a.Id, Helipad.X, Helipad.Z);
                }
            }
        }

        Helipad.BoardedNpcIds.Clear();

        string headline = $"🚁 应急直升机已搭载 {Helipad.DepartedNpcIds.Count} 人升空脱离受灾城市！停机坪永久清空（乘客：{string.Join("、", departedNames.Take(4))}{(departedNames.Count > 4 ? "等" : "")}）";
        RecordTimelineStep("乘机撤离", headline);
        PushWorldFeedEvent(WorldFeedKind.Alliance, "car_go", headline, -1, Helipad.X, Helipad.Z);
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, headline, Helipad.X, Helipad.Z));
    }

    /// <summary>
    /// 极端打击/强灾毁机迫降：停机坪直升机报废，舱内尚未起飞的乘客承受真实物理伤害并强制下机（绝不变无敌掩体！）
    /// </summary>
    public void DestroyEvacAircraft(string reason = "极端灾难冲击")
    {
        if (!Helipad.IsOperational) return;
        Helipad.State = EvacAircraftState.Destroyed;
        Helipad.Integrity = 0f;

        for (int i = 0; i < Helipad.BoardedNpcIds.Count; i++)
        {
            int nid = Helipad.BoardedNpcIds[i];
            if (nid < 0 || nid >= Agents.Count) continue;
            var a = Agents[nid];
            a.IsBoardedEvacAircraft = false;
            if (!a.IsAlive) continue;

            float dmg = a.ScaleIncomingDamage(0.35f);
            a.Health -= dmg;
            a.Panic = Math.Clamp(a.Panic + 0.40f, 0f, 1f);
            // 散落在停机坪外围避免叠在一点
            float ang = i * (MathF.PI * 2f / Math.Max(1, Helipad.BoardedNpcIds.Count));
            a.X = Helipad.X + MathF.Cos(ang) * 7f;
            a.Z = Helipad.Z + MathF.Sin(ang) * 7f;

            if (a.Health <= 0f)
            {
                a.Health = 0f;
                a.CurrentAction = ActionType.Dead;
                a.CauseOfDeath = DeathCause.Fire;
                a.PushMemory(ElapsedSimHours, $"在停机坪等待起飞时直升机遭{reason}毁机遇难！", 1.0f);
            }
            else
            {
                a.PushMemory(ElapsedSimHours, $"应急直升机起飞前遭{reason}报废，负伤被迫紧急下机求生！", 0.98f);
            }
        }

        Helipad.BoardedNpcIds.Clear();
        string alert = $"💥 毁机报废：城郊停机坪应急直升机在起飞前遭{reason}损毁报废，舱内乘客负伤被迫下机！";
        RecordTimelineStep("毁机报废", alert);
        PushWorldFeedEvent(WorldFeedKind.Death, "skull_danger", alert, -1, Helipad.X, Helipad.Z);
        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Critical, alert, Helipad.X, Helipad.Z));
    }

    /// <summary>
    /// 执行 AI 自主发起的防空洞/抗灾庇护所建造、加固、公共存粮或入住指令（严格校验物资与工具门槛，绝不白嫖无敌！）
    /// </summary>
    public bool ApplyShelterAction(NPCAgent actor, ShelterActionOrder order)
    {
        if (!actor.IsAlive || actor.HasEscapedRegion || actor.IsTrapped) return false;
        string act = (order.ActionType ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(act) || act == "none") return false;

        if (act == "build")
        {
            // 若 24m 内已有完好掩体，自动转为协作加固扩容而非叠罗汉乱建
            BuiltShelter? nearby = FindNearestOperationalShelter(actor.X, actor.Z, maxDist: 24f);
            if (nearby != null)
                return ApplyShelterAction(actor, order with { ActionType = "reinforce", ShelterId = nearby.Id });

            if (BuiltShelters.Count(s => s.IsOperational) >= MaxBuiltShelters)
                return false;

            // 校验硬核建造代价（三选一：工具+少量口粮 / 自身充裕物资 / KOL 公共粮仓）
            bool hasUsableTool = actor.EquippedTool != null && actor.EquippedTool.Durability >= 0.25f;
            bool paid = false;
            float initialFoodStock = 0f;

            if (actor.IsKol && actor.FactionSupplies >= 2.5f)
            {
                actor.FactionSupplies -= 1.4f;
                initialFoodStock = 1.2f;
                if (hasUsableTool) actor.EquippedTool!.Durability = MathF.Max(0f, actor.EquippedTool.Durability - 0.15f);
                paid = true;
            }
            else if (hasUsableTool && actor.SuppliesDays >= 1.10f)
            {
                actor.EquippedTool!.Durability = MathF.Max(0f, actor.EquippedTool.Durability - 0.25f);
                actor.SuppliesDays -= 0.35f;
                initialFoodStock = actor.SuppliesDays >= 2.2f ? 0.6f : 0f;
                if (initialFoodStock > 0f) actor.SuppliesDays -= initialFoodStock;
                paid = true;
            }
            else if (actor.SuppliesDays >= 1.75f)
            {
                actor.SuppliesDays -= 0.85f;
                paid = true;
            }

            if (!paid)
            {
                actor.PushMemory(ElapsedSimHours, "想修建防空洞但缺乏足够物资储备或工具，需先搜集粮食/制作工具", 0.72f);
                return false;
            }

            bool isBuilder = actor.Role == AgentRole.Engineer
                || actor.Occupation.Contains("建筑", StringComparison.Ordinal)
                || actor.Occupation.Contains("工程", StringComparison.Ordinal)
                || actor.Occupation.Contains("工兵", StringComparison.Ordinal)
                || actor.Occupation.Contains("电工", StringComparison.Ordinal)
                || actor.Occupation.Contains("木匠", StringComparison.Ordinal)
                || actor.Occupation.Contains("钳工", StringComparison.Ordinal);

            // 严格将地堡选址于郊区/旷野空旷草地（远离道路 >= 6m、不穿建筑、不占停机坪、不叠已有地堡），绝不放在马路上！
            var (sx, sz) = Layout.FindNearestSuburbanOpenBunkerSite(actor.X, actor.Z, BuiltShelters);
            string cleanName = string.IsNullOrWhiteSpace(order.Name) ? $"{actor.Name}的{GetDefaultShelterName(order.Kind)}" : order.Name.Trim();
            if (cleanName.Length > 16) cleanName = cleanName[..16];

            float prot = 0.64f + (isBuilder ? 0.14f : 0f) + (hasUsableTool ? 0.08f : 0f);
            var shelter = new BuiltShelter
            {
                Id = BuiltShelters.Count,
                Name = cleanName,
                Kind = order.Kind,
                BuilderNpcId = actor.Id,
                BuilderName = actor.Name,
                BuilderOccupation = actor.Occupation,
                BuiltAtSimHour = ElapsedSimHours,
                X = sx,
                Z = sz,
                Radius = isBuilder ? 10f : 8.5f,
                Capacity = isBuilder ? 10 : 7,
                Integrity = 1.0f,
                ProtectionLevel = Math.Clamp(prot, 0.58f, 0.90f),
                StoredFoodDays = initialFoodStock
            };

            BuiltShelters.Add(shelter);
            actor.SheltersBuiltCount++;
            if (actor.VehicleId is int bvid && bvid >= 0 && bvid < Vehicles.Count)
            {
                Vehicles[bvid].PassengerIds.Remove(actor.Id);
                actor.VehicleId = null;
            }
            actor.CurrentAction = ActionType.FortifyShelter;
            actor.X = sx;
            actor.Z = sz;
            actor.VelX = 0f;
            actor.VelZ = 0f;
            actor.WalkEdgeId = -1;
            actor.TargetX = sx;
            actor.TargetZ = sz;
            actor.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold, Reason = $"已进入【{shelter.Name}】内部" };

            // 建造者直接进入地堡内部空间（人藏在地堡内而非站在外面，直到地堡耐久耗尽坍塌才撤出）
            actor.ShelteredInId = shelter.Id;
            actor.ActiveShelterFireMitigation = shelter.GetMitigation(ShelterThreatChannel.Fire);
            actor.ActiveShelterBlastMitigation = shelter.GetMitigation(ShelterThreatChannel.BlastKinetic);
            actor.ActiveShelterBioMitigation = shelter.GetMitigation(ShelterThreatChannel.ToxicBio);
            actor.ActiveShelterThermalMitigation = shelter.GetMitigation(ShelterThreatChannel.Thermal);
            actor.ActiveShelterZombieMitigation = shelter.GetMitigation(ShelterThreatChannel.ZombieMelee);
            shelter.OccupantCount = 1;
            shelter.PeakOccupants = 1;

            string msg = $"🏗️ 郊区地堡建成：{actor.Occupation}{actor.Name} 在郊区空地建成并进入【{shelter.Name}】({shelter.GetKindLabel()} · 容{shelter.Capacity}人 · 防护{shelter.ProtectionLevel * 100:F0}%)！";
            actor.PushMemory(ElapsedSimHours, msg, 0.96f);
            RecordTimelineStep("自建掩体", $"{actor.Occupation}{actor.Name}建成【{shelter.Name}】({shelter.GetKindLabel()})");
            PushWorldFeedEvent(WorldFeedKind.Milestone, "craft_idea", msg, actor.Id, sx, sz);
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(NewsAlertSeverity.Info, msg, sx, sz));
            return true;
        }

        BuiltShelter? targetShelter = ResolveTargetShelter(actor, order.ShelterId);
        if (targetShelter == null || !targetShelter.IsOperational) return false;

        if (act == "reinforce")
        {
            bool hasTool = actor.EquippedTool != null && actor.EquippedTool.Durability >= 0.15f;
            if (hasTool)
                actor.EquippedTool!.Durability = MathF.Max(0f, actor.EquippedTool.Durability - 0.15f);
            else if (actor.SuppliesDays >= 1.35f)
                actor.SuppliesDays -= 0.40f;
            else
                return false;

            targetShelter.Integrity = MathF.Min(1.0f, targetShelter.Integrity + 0.32f);
            targetShelter.ProtectionLevel = MathF.Min(0.92f, targetShelter.ProtectionLevel + 0.04f);
            targetShelter.Capacity = Math.Min(16, targetShelter.Capacity + 2);
            targetShelter.ReinforceCount++;

            string msg = $"🔧 加固掩体：{actor.Occupation}{actor.Name} 修缮加固了【{targetShelter.Name}】（耐久{targetShelter.Integrity * 100:F0}% · 容{targetShelter.Capacity}人）！";
            actor.PushMemory(ElapsedSimHours, msg, 0.88f);
            PushWorldFeedEvent(WorldFeedKind.Alliance, "craft_idea", msg, actor.Id, targetShelter.X, targetShelter.Z);
            return true;
        }

        if (act == "stock_food")
        {
            float req = order.FoodDays > 0.1f ? order.FoodDays : 1.0f;
            float maxGive = MathF.Max(0f, actor.SuppliesDays - 1.0f); // 严格遵守生存第一原则，给自己留足 1 天底线粮
            float give = MathF.Min(req, maxGive);
            if (give < 0.25f) return false;

            actor.SuppliesDays -= give;
            targetShelter.StoredFoodDays += give;
            actor.PushMemory(ElapsedSimHours, $"向【{targetShelter.Name}】公共粮仓存入 {give:F1} 天应急口粮", 0.84f);
            PushWorldFeedEvent(
                WorldFeedKind.Alliance,
                "ally_shake",
                $"🥫 掩体囤粮：{actor.Occupation}{actor.Name} 向【{targetShelter.Name}】存入 {give:F1}天口粮（现存{targetShelter.StoredFoodDays:F1}天）！",
                actor.Id, targetShelter.X, targetShelter.Z);
            return true;
        }

        if (act == "enter")
        {
            if (targetShelter.OccupantCount >= targetShelter.Capacity && actor.ShelteredInId != targetShelter.Id)
            {
                actor.PushMemory(ElapsedSimHours, $"【{targetShelter.Name}】地堡内部已满员({targetShelter.Capacity}/{targetShelter.Capacity})，需另寻其他掩体或新建", 0.80f);
                return false;
            }
            float dx = targetShelter.X - actor.X;
            float dz = targetShelter.Z - actor.Z;
            if (dx * dx + dz * dz <= 8.0f * 8.0f)
            {
                if (actor.VehicleId is int evid && evid >= 0 && evid < Vehicles.Count)
                {
                    Vehicles[evid].PassengerIds.Remove(actor.Id);
                    actor.VehicleId = null;
                }
                actor.ShelteredInId = targetShelter.Id;
                actor.X = targetShelter.X;
                actor.Z = targetShelter.Z;
                actor.VelX = 0f;
                actor.VelZ = 0f;
                actor.WalkEdgeId = -1;
                actor.CurrentAction = ActionType.FortifyShelter;
                actor.MovePlan = new AutonomousMovePlan { Mode = MoveMode.Hold, Reason = $"已进入【{targetShelter.Name}】内部" };
            }
            else
            {
                actor.CurrentAction = ActionType.FortifyShelter;
                actor.MovePlan = new AutonomousMovePlan
                {
                    Mode = MoveMode.GotoPoint,
                    TargetX = targetShelter.X,
                    TargetZ = targetShelter.Z,
                    Style = RouteStyle.DetourSafe,
                    Reason = $"前往进入【{targetShelter.Name}】"
                };
            }
            actor.PushMemory(ElapsedSimHours, $"决定前往并进入郊区地堡【{targetShelter.Name}】({targetShelter.GetKindLabel()})内部避险", 0.85f);
            return true;
        }

        return false;
    }

    private BuiltShelter? FindNearestOperationalShelter(float x, float z, float maxDist)
    {
        float maxD2 = maxDist * maxDist;
        BuiltShelter? best = null;
        float bestD2 = maxD2;
        for (int i = 0; i < BuiltShelters.Count; i++)
        {
            var sh = BuiltShelters[i];
            if (!sh.IsOperational) continue;
            float d2 = (sh.X - x) * (sh.X - x) + (sh.Z - z) * (sh.Z - z);
            if (d2 <= bestD2) { bestD2 = d2; best = sh; }
        }
        return best;
    }

    private BuiltShelter? ResolveTargetShelter(NPCAgent actor, int? shelterId)
    {
        if (shelterId is int sid && sid >= 0 && sid < BuiltShelters.Count && BuiltShelters[sid].IsOperational)
            return BuiltShelters[sid];
        return FindNearestOperationalShelter(actor.X, actor.Z, maxDist: Config.MapSizeMeters);
    }

    private static string GetDefaultShelterName(ShelterKind kind) => kind switch
    {
        ShelterKind.BioHermetic   => "密闭隔离舱",
        ShelterKind.ThermalCamp   => "抗寒保暖营",
        ShelterKind.FirebreakFort => "防火防尸堡",
        _                         => "加固防空洞"
    };

    /// <summary>
    /// 当 AI 自主选择抄近道（ShortcutOffroad）或已靠近自由坐标/目标人物最后 28m 时，直接精准步行移动（自动贴建筑避障）
    /// </summary>
    private bool TryComputeDirectAutonomousMove(NPCAgent npc, float speedMps, bool immediateDanger, out float vx, out float vz)
    {
        vx = 0f;
        vz = 0f;
        if (immediateDanger || npc.MovePlan is not AutonomousMovePlan plan) return false;

        float tx, tz;
        float stopDist;
        if (plan.Mode == MoveMode.GotoNpc && plan.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && Agents[tid].IsAlive)
        {
            tx = Agents[tid].X;
            tz = Agents[tid].Z;
            stopDist = 6.5f;
        }
        else if (plan.Mode == MoveMode.GotoPoint && plan.TargetX.HasValue && plan.TargetZ.HasValue)
        {
            tx = plan.TargetX.Value;
            tz = plan.TargetZ.Value;
            stopDist = 4.0f;
        }
        else if (plan.Mode == MoveMode.GotoLandmark && TryResolveLandmarkPoint(plan.Landmark, out float lx, out float lz))
        {
            bool isHelipadGoal = plan.Landmark.Equals("helipad", StringComparison.OrdinalIgnoreCase);
            bool isRegionalExit = isHelipadGoal
                || plan.Landmark.Equals("south_gate", StringComparison.OrdinalIgnoreCase)
                || plan.Landmark.Equals("east_suburb", StringComparison.OrdinalIgnoreCase)
                || plan.Landmark.Equals("west_suburb", StringComparison.OrdinalIgnoreCase)
                || plan.Landmark.Equals("north_camp", StringComparison.OrdinalIgnoreCase);
            if (plan.Style != RouteStyle.ShortcutOffroad && !isRegionalExit)
                return false;
            tx = lx;
            tz = lz;
            stopDist = isHelipadGoal ? 6.0f : (isRegionalExit ? 2.5f : 8.0f);
        }
        else
        {
            return false;
        }

        float dx = tx - npc.X;
        float dz = tz - npc.Z;
        float dist = MathF.Sqrt(dx * dx + dz * dz);

        // 仅当 AI 明确选择抄近道、接近目标 28m 内、或沿郊区靠近停机坪/地标最后 90m 时接管直步（避免外环路网无法直达停机坪）
        bool isExitGoal = plan.Mode == MoveMode.GotoLandmark && plan.Landmark is "helipad" or "south_gate" or "east_suburb" or "west_suburb" or "north_camp";
        bool allowDirect = plan.Style == RouteStyle.ShortcutOffroad || dist <= 28f || (isExitGoal && dist <= 90f);
        if (!allowDirect) return false;

        if (dist <= stopDist)
        {
            vx = 0f;
            vz = 0f;
            return true;
        }

        float moveSpd = MathF.Max(1.65f, speedMps);
        vx = (dx / dist) * moveSpd;
        vz = (dz / dist) * moveSpd;
        return true;
    }

    /// <summary>
    /// 面对面交流网（18m 半径）：
    /// 1) 交换彼此掌握的私有灾难碎片线索（仅当本局存在未解隐藏危机时）；
    /// 2) 面对面传授已内化的个人学习心得给非敌对同伴，在全城自发形成知识传播网！
    /// </summary>
    private void StepFaceToFaceExchanges(float dtSec)
    {
        _faceToFaceTimerSec += dtSec;
        if (_faceToFaceTimerSec < 2.5f) return;
        _faceToFaceTimerSec = 0f;

        // 灾爆后彻底停止交换仅用于灾前破局的危机线索，避免灾后仍在全城刷屏“线索互通”
        bool canExchangeClues = CrisisPlan != null && !CrisisPlan.IsFullySolved && RemainingCountdownHours > 0f;

        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.VehicleId != null) continue;

            bool hasClue = canExchangeClues && a.KnownClues.Count > 0;
            bool canTeachInsight = a.PersonalInsights.Count > 0
                                   && a.CurrentAction != ActionType.LootSupplies
                                   && (ElapsedSimHours - a.LastFaceTeachSimHour >= 1.2f);
            // 第一原则：先保证自己安全存活且无重伤/未受困，有余力且非极端利己者才顺路对 18m 内遇险同伴施救
            bool canOfferMutualAid = a.Health >= 0.58f && !a.IsBleeding && !a.IsTrapped && !a.IsShockFrozen
                                     && a.CurrentAction != ActionType.LootSupplies
                                     && (a.Traits.Altruism >= 0.42f || a.Role is AgentRole.Doctor or AgentRole.Police or AgentRole.CommunityLeader);
            if (!hasClue && !canTeachInsight && !canOfferMutualAid) continue;

            _spatial.QueryRadius(a, 18f, _neighborBuf);
            bool exchangedClueThisNpc = false;
            bool taughtInsightThisNpc = false;
            bool helpedDistressedThisNpc = false;

            for (int j = 0; j < _neighborBuf.Count; j++)
            {
                var b = _neighborBuf[j];
                if (!b.IsAlive || b.Id == a.Id || b.VehicleId != null) continue;

                // 1) 面对面交换危机碎片线索
                if (hasClue && !exchangedClueThisNpc)
                {
                    string? newClue = null;
                    for (int c = 0; c < a.KnownClues.Count; c++)
                    {
                        if (!b.KnownClues.Contains(a.KnownClues[c]))
                        {
                            newClue = a.KnownClues[c];
                            break;
                        }
                    }
                    if (newClue != null)
                    {
                        b.KnownClues.Add(newClue);
                        if (b.KnownClues.Count > 6) b.KnownClues.RemoveAt(0);
                        a.LastMetNpcId = b.Id; a.LastMetSimHour = ElapsedSimHours;
                        b.LastMetNpcId = a.Id; b.LastMetSimHour = ElapsedSimHours;
                        CrisisPlan!.TryAddPublicClue(newClue);

                        a.PushMemory(ElapsedSimHours, $"与 {b.Occupation}{b.Name} 街头会面，分享了关键灾难线索", 0.85f);
                        b.PushMemory(ElapsedSimHours, $"与 {a.Occupation}{a.Name} 会面得知线索：{newClue}", 0.90f);
                        // 线索交换依然 100% 真实生效，但对底部广场播报做防刷屏节流，避免刷爆广场挤走 AI 真人对话与推举
                        if (_clueFeedBroadcastCount < 6 || ElapsedSimHours - _lastClueFeedSimHour >= 2.5f)
                        {
                            _clueFeedBroadcastCount++;
                            _lastClueFeedSimHour = ElapsedSimHours;
                            PushWorldFeedEvent(
                                WorldFeedKind.Alliance,
                                "ally_shake",
                                $"🔎 线索互通：{a.Occupation}{a.Name} 与 {b.Occupation}{b.Name} 会面交换了灾情线索！",
                                a.Id, a.X, a.Z);
                        }
                        exchangedClueThisNpc = true;
                    }
                }

                // 2) 面对面传授个人学习心得（排除正在暴力掠夺者）
                if (canTeachInsight && !taughtInsightThisNpc && b.CurrentAction != ActionType.LootSupplies)
                {
                    if (ApplyKnowledgeTeaching(a, b, customInsight: null, viaFaceToFace: true))
                    {
                        a.LastFaceTeachSimHour = ElapsedSimHours;
                        taughtInsightThisNpc = true;
                    }
                }

                // 3) 面对面余力施救：路遇流血、被困、惊恐僵直或极度缺粮同伴，在确保自身存活前提下施以援手！
                if (canOfferMutualAid && !helpedDistressedThisNpc && b.HasAnyDistress && b.CurrentAction != ActionType.LootSupplies)
                {
                    if (b.IsTrapped && ApplyNpcAidAction(a, new NpcAidOrder("rescue", b.Id, "街头合力拉出脱困")))
                        helpedDistressedThisNpc = true;
                    else if ((b.IsBleeding || b.InfectionState == HealthInfectionState.Infected)
                             && (a.Role == AgentRole.Doctor || a.ActiveMedicalProtection > 0.25f || a.Traits.Altruism >= 0.55f)
                             && ApplyNpcAidAction(a, new NpcAidOrder("heal", b.Id, "现场紧急包扎止血")))
                        helpedDistressedThisNpc = true;
                    else if (b.IsShockFrozen && ApplyNpcAidAction(a, new NpcAidOrder("calm", b.Id, "现场安抚稳心")))
                        helpedDistressedThisNpc = true;
                    else if (b.SuppliesDays < 0.75f && a.SuppliesDays >= 2.1f && a.Traits.Altruism >= 0.55f
                             && ApplyNpcAidAction(a, new NpcAidOrder("share_food", b.Id, "分出口粮应急")))
                        helpedDistressedThisNpc = true;
                }

                if ((!hasClue || exchangedClueThisNpc) && (!canTeachInsight || taughtInsightThisNpc) && (!canOfferMutualAid || helpedDistressedThisNpc))
                    break;
            }
        }
    }

    /// <summary>
    /// 持续伤病困境演化 + 真实突发意外（摔伤刮伤流血、废墟压困、急性惊恐僵直与医院自救）
    /// </summary>
    private void StepAfflictionsAndAccidents(float dtSec)
    {
        float hospX = Layout.HospitalPoint.X;
        float hospZ = Layout.HospitalPoint.Z;

        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive) continue;

            // 1. 持续流血失血结算（未及时止血将流血致死！）
            if (a.IsBleeding)
            {
                // 自己坚持走到医院 22m 内可自行取医疗包止血
                float hdx = a.X - hospX;
                float hdz = a.Z - hospZ;
                if (hdx * hdx + hdz * hdz <= 22f * 22f)
                {
                    a.IsBleeding = false;
                    a.BleedingSeverity = 0f;
                    a.Health = MathF.Min(1f, a.Health + 0.16f);
                    a.PushMemory(ElapsedSimHours, "撑到市中心医院自行找到急救包完成止血包扎！", 0.90f);
                }
                else if (a.ActiveMedicalProtection >= 0.45f)
                {
                    // 持有自制医疗防护工具可应急自救止血
                    a.IsBleeding = false;
                    a.BleedingSeverity = 0f;
                    a.Health = MathF.Min(1f, a.Health + 0.12f);
                    a.PushMemory(ElapsedSimHours, $"紧急使用自制【{a.EquippedTool!.Name}】自行止血脱险！", 0.90f);
                }
                else
                {
                    float bleedDps = 0.008f + Math.Clamp(a.BleedingSeverity, 0.2f, 1.0f) * 0.011f;
                    a.Health -= a.ScaleIncomingDamage(bleedDps * dtSec);
                    a.Panic = Math.Clamp(a.Panic + 0.04f * dtSec, 0f, 1f);
                    if (a.Health <= 0f)
                    {
                        a.Health = 0f;
                        a.CurrentAction = ActionType.Dead;
                        a.CauseOfDeath = DeathCause.UntreatedBleeding;
                        a.PushMemory(ElapsedSimHours, "意外负伤后持续流血且未能获得及时救治，失血过多身亡", 1.0f);
                        continue;
                    }
                }
            }

            // 2. 废墟/障碍受困结算（无法独立行走并持续微掉血，久困后强韧或力量健壮者有概率自脱，老幼几乎必须等救）
            if (a.IsTrapped)
            {
                a.TrappedTimerSec += dtSec;
                a.Health -= a.ScaleIncomingDamage(0.0045f * dtSec);
                a.Panic = Math.Clamp(a.Panic + 0.05f * dtSec, 0f, 1f);
                if (a.Health <= 0f)
                {
                    a.Health = 0f;
                    a.CurrentAction = ActionType.Dead;
                    a.CauseOfDeath = DeathCause.DelayedRescue;
                    a.PushMemory(ElapsedSimHours, "被废墟重物压困迟迟无人施救，最终体力耗尽遇难", 1.0f);
                    continue;
                }
                bool canSelfEscape = a.PhysicalStrength >= 1.06f || (a.Traits.Resilience >= 0.72f && a.PhysicalStrength >= 0.88f);
                if (a.TrappedTimerSec > 75f && canSelfEscape && _rng.NextDouble() < 0.06 * a.PhysicalStrength * dtSec)
                {
                    a.IsTrapped = false;
                    a.TrappedTimerSec = 0f;
                    a.PushMemory(ElapsedSimHours, "耗尽全力独自推开碎石勉强爬出困境！", 0.88f);
                }
            }

            // 3. 急性创伤惊恐僵直倒计时
            if (a.IsShockFrozen)
            {
                a.ShockFrozenTimerSec -= dtSec;
                if (a.ShockFrozenTimerSec <= 0f)
                {
                    a.IsShockFrozen = false;
                    a.ShockFrozenTimerSec = 0f;
                }
            }
        }

        // 每 5.5 秒抽检一次突发意外事件（保持真实频率，不会满城全员同时流血）
        _afflictionTimerSec += dtSec;
        if (_afflictionTimerSec < 5.5f) return;
        _afflictionTimerSec = 0f;

        int bleedingCount = 0, trappedCount = 0;
        for (int i = 0; i < Agents.Count; i++)
        {
            if (Agents[i].IsAlive && Agents[i].IsBleeding) bleedingCount++;
            if (Agents[i].IsAlive && Agents[i].IsTrapped) trappedCount++;
        }

        int maxBleed = Math.Max(3, Agents.Count / 8);
        int maxTrap = Math.Max(2, Agents.Count / 16);

        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsAlive || a.VehicleId != null) continue;

            float hazard = Grid.SampleHazardAt(a.X, a.Z);
            // A) 意外刮伤/摔伤流血：严格遵守物理因果——仅在无完好掩体遮蔽且处于灾害危险区、或正在惊慌奔逃移动时才可能负伤流血，
            // 彻底杜绝安静待在无灾防空洞内仅因低血量/饥饿就凭空“奔逃摔倒划破动脉”的反物理 Bug！
            if (!a.IsBleeding && bleedingCount < maxBleed)
            {
                bool exposedToHazard = hazard > 0.24f && !a.ShelteredInId.HasValue;
                bool movingFast = (a.VelX * a.VelX + a.VelZ * a.VelZ) > 0.35f;
                bool panicRunning = movingFast && a.Panic > 0.65f && a.CurrentAction is ActionType.FleeDanger or ActionType.Evacuate;
                bool risky = exposedToHazard || panicRunning;
                if (risky && _rng.NextDouble() < (exposedToHazard && a.Health < 0.78f ? 0.045 : 0.018))
                {
                    string cause = exposedToHazard ? "躲避险情时被飞溅玻璃/碎石划伤" : "惊慌奔逃中摔倒划破动脉";
                    InflictBleeding(a, severity: 0.45f + (float)_rng.NextDouble() * 0.40f, cause);
                    bleedingCount++;
                }
            }

            // B) 灾期高危区碎石压困
            if (!a.IsTrapped && trappedCount < maxTrap && RemainingCountdownHours <= 0f && hazard > 0.42f && a.Health < 0.85f && _rng.NextDouble() < 0.016)
            {
                InflictTrapped(a, "附近建筑物碎裂倒塌压住双腿");
                trappedCount++;
            }

            // C) 急性恐慌崩溃僵直
            if (!a.IsShockFrozen && !a.IsTrapped && a.Panic > 0.88f && a.Traits.Resilience < 0.48f && _rng.NextDouble() < 0.03)
            {
                a.IsShockFrozen = true;
                a.ShockFrozenTimerSec = 14f;
                a.PushMemory(ElapsedSimHours, "目睹惨烈灾情陷入急性惊恐僵直，急需同伴安抚拉一把！", 0.85f);
                PushWorldFeedEvent(
                    WorldFeedKind.Conflict,
                    "sos_help",
                    $"😱 崩溃僵直：{a.Occupation}{a.Name} 过度惊恐呆立原地，急需同伴安抚带离！",
                    a.Id, a.X, a.Z);
            }
        }
    }

    public void InflictBleeding(NPCAgent npc, float severity, string reason)
    {
        if (!npc.IsAlive || npc.IsBleeding) return;
        npc.IsBleeding = true;
        npc.BleedingSeverity = Math.Clamp(severity, 0.25f, 1.0f);
        npc.Panic = Math.Clamp(npc.Panic + 0.25f, 0f, 1f);
        npc.PushMemory(ElapsedSimHours, $"[意外流血] {reason}，伤口持续流血急需医生或急救包止血！", 0.94f);
        PushWorldFeedEvent(
            WorldFeedKind.Conflict,
            "medic_heart",
            $"🩸 意外流血：{npc.Occupation}{npc.Name} {reason}，持续掉血急需止血救治！",
            npc.Id, npc.X, npc.Z);
    }

    public void InflictTrapped(NPCAgent npc, string reason)
    {
        if (!npc.IsAlive || npc.IsTrapped) return;
        npc.IsTrapped = true;
        npc.TrappedTimerSec = 0f;
        npc.Panic = Math.Clamp(npc.Panic + 0.35f, 0f, 1f);
        npc.PushMemory(ElapsedSimHours, $"[压困求救] {reason}，动弹不得急需同伴拉出脱困！", 0.96f);
        PushWorldFeedEvent(
            WorldFeedKind.Conflict,
            "sos_help",
            $"🪨 受困求救：{npc.Occupation}{npc.Name} {reason}，动弹不得急需施救！",
            npc.Id, npc.X, npc.Z);
    }

    /// <summary>
    /// 统一互助施救与危难呼救落地入口（严格遵守「第一原则：先保自己活下去，余力之下再救更多人」！）
    /// </summary>
    public bool ApplyNpcAidAction(NPCAgent actor, NpcAidOrder order)
    {
        if (!actor.IsAlive) return false;
        string act = (order.ActionType ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(act)) return false;

        // 1) 陷入危难时的主动呼救（beg_help）
        if (act is "beg_help" or "beg_food" or "sos")
        {
            if (ElapsedSimHours - actor.LastDistressCallSimHour < 0.8f) return false;
            actor.LastDistressCallSimHour = ElapsedSimHours;
            DistressCallsThisRun++;
            string need = actor.HasAnyDistress ? actor.GetCompactDistressTag() : "物资短缺求援";
            string note = string.IsNullOrWhiteSpace(order.Note) ? $"急需援助({need})" : order.Note.Trim();
            actor.PushMemory(ElapsedSimHours, $"向全城发出危难呼救：{note}", 0.88f);
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "sos_help",
                $"🆘 危难求助：{actor.Occupation}{actor.Name} [{need}] —「{note}」",
                actor.Id, actor.X, actor.Z);
            return true;
        }

        // 查找施救对象（若未填 targetId 但需要自救止血则支持自救）
        NPCAgent? target = (order.TargetNpcId is int tid && tid >= 0 && tid < Agents.Count && Agents[tid].IsAlive)
            ? Agents[tid]
            : null;

        if (act == "heal")
        {
            // 允许流血者靠医院/医疗工具自救，或有余力的同伴为伤员止血治疗
            if (target == null || target.Id == actor.Id)
            {
                if (!actor.IsBleeding && actor.InfectionState != HealthInfectionState.Infected) return false;
                if (actor.Role != AgentRole.Doctor && actor.ActiveMedicalProtection < 0.25f) return false;
                actor.IsBleeding = false;
                actor.BleedingSeverity = 0f;
                actor.Health = MathF.Min(1f, actor.Health + 0.18f);
                if (actor.InfectionState == HealthInfectionState.Infected)
                    actor.InfectionState = HealthInfectionState.Recovered;
                actor.PushMemory(ElapsedSimHours, "凭借医疗技能/药具成功完成自救止血！", 0.90f);
                return true;
            }

            // 第一原则保护：自己重伤濒危或被困时无法顾及他人
            if (actor.Health < 0.40f || actor.IsTrapped) return false;
            if (!target.IsBleeding && target.Health >= 0.88f && target.InfectionState != HealthInfectionState.Infected) return false;

            bool isMedic = actor.Role == AgentRole.Doctor || actor.ActiveMedicalProtection >= 0.30f;
            float healAmt = isMedic ? 0.32f : 0.18f;
            bool stoppedBleed = target.IsBleeding;
            bool curedInf = isMedic && target.InfectionState == HealthInfectionState.Infected;

            target.IsBleeding = false;
            target.BleedingSeverity = 0f;
            target.Health = MathF.Min(1.0f, target.Health + healAmt);
            if (curedInf) target.InfectionState = HealthInfectionState.Recovered;

            RecordAidBond(actor, target, stoppedBleed ? "紧急止血包扎" : (curedInf ? "给药压制感染" : "紧急包扎救治"), "medic_heart", "🩹 急救止血");
            return true;
        }

        if (target == null || target.Id == actor.Id) return false;

        if (act == "share_food")
        {
            // 严格遵守生存第一原则：先留够自己活命的口粮，绝不把自己饿死！
            float giveAmt = 0f;
            if (actor.IsKol && actor.FactionSupplies >= 2.0f)
            {
                giveAmt = 1.1f;
                actor.FactionSupplies -= giveAmt;
            }
            else if (actor.SuppliesDays >= 1.60f)
            {
                giveAmt = MathF.Min(1.05f, actor.SuppliesDays - 0.95f);
                actor.SuppliesDays -= giveAmt;
            }
            if (giveAmt <= 0.20f) return false;

            target.SuppliesDays += giveAmt;
            target.Panic = MathF.Max(0f, target.Panic - 0.18f);
            RecordAidBond(actor, target, $"分出 {giveAmt:F1} 天口粮救命", "ally_shake", "🍞 分粮互助");
            return true;
        }

        if (act == "rescue")
        {
            if (actor.Health < 0.45f || actor.IsTrapped || !target.IsTrapped) return false;
            target.IsTrapped = false;
            target.TrappedTimerSec = 0f;
            target.Health = MathF.Min(1f, target.Health + 0.08f);
            target.Panic = MathF.Max(0f, target.Panic - 0.22f);
            RecordAidBond(actor, target, "合力推开废墟拉出脱困", "salute_rally", "🛟 废墟施救");
            return true;
        }

        if (act == "calm")
        {
            if (actor.Health < 0.40f || (!target.IsShockFrozen && target.Panic < 0.60f)) return false;
            target.IsShockFrozen = false;
            target.ShockFrozenTimerSec = 0f;
            target.Panic = MathF.Max(0.15f, target.Panic - 0.40f);
            RecordAidBond(actor, target, "安抚稳住惊恐心神", "medic_heart", "💚 心理安抚");
            return true;
        }

        if (act == "share_tool")
        {
            if (actor.EquippedTool == null || actor.EquippedTool.Durability < 0.30f || target.EquippedTool != null) return false;
            target.EquippedTool = actor.EquippedTool.CloneForFollower();
            RecordAidBond(actor, target, $"共享防护工具【{actor.EquippedTool.Name}】", "craft_idea", "🛠️ 工具援手");
            return true;
        }

        return false;
    }

    private void RecordAidBond(NPCAgent helper, NPCAgent recipient, string actionDesc, string stickerId, string feedPrefix)
    {
        helper.TimesHelpedOthers++;
        recipient.TimesRescued++;
        recipient.LastSavedByNpcId = helper.Id;
        MutualAidSavesThisRun++;

        helper.PushMemory(ElapsedSimHours, $"在保住自身前提下对 {recipient.Occupation}{recipient.Name} {actionDesc}", 0.88f);
        recipient.PushMemory(ElapsedSimHours, $"[救命之恩] 危难之际获 {helper.Occupation}{helper.Name} {actionDesc}，铭记于心！", 0.95f);

        if (MutualAidSavesThisRun <= 10)
            RecordTimelineStep("互助施救", $"{helper.Occupation}{helper.Name}对{recipient.Occupation}{recipient.Name}{actionDesc}");

        PushWorldFeedEvent(
            WorldFeedKind.Alliance,
            stickerId,
            $"{feedPrefix}：{helper.Occupation}{helper.Name} 为 {recipient.Occupation}{recipient.Name} {actionDesc}！",
            helper.Id, helper.X, helper.Z);
    }

    private void OnNpcActionChanged(NPCAgent npc)
    {
        if (npc.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger)
        {
            if (npc.AiTargetIntent == "north_camp")
            {
                var camp = Layout.SafeZoneCamps[_rng.Next(Layout.SafeZoneCamps.Count)];
                npc.TargetX = camp.X + (float)(_rng.NextDouble() * 2 - 1) * 24f;
                npc.TargetZ = camp.Z - 4f - (float)_rng.NextDouble() * 16f;
            }
            else
            {
                var (sx, sz) = FindSafestEscapeTarget(npc.X, npc.Z);
                npc.TargetX = sx;
                npc.TargetZ = sz;
            }

            // 若当前人行道正好背离北山（向南走），允许在原地转身换到反向人行道边以立刻向北撤离
            if (npc.WalkEdgeId >= 0 && npc.WalkEdgeId < Roads.Edges.Count)
            {
                var curEdge = Roads.Edges[npc.WalkEdgeId];
                var na = Roads.Nodes[curEdge.FromNodeId];
                var nb = Roads.Nodes[curEdge.ToNodeId];
                if (nb.Z > na.Z + 10f)
                {
                    int rev = FindReverseEdge(curEdge.FromNodeId, curEdge.ToNodeId);
                    if (rev >= 0)
                    {
                        npc.WalkEdgeId = rev;
                        npc.WalkProgress = 1f - npc.WalkProgress;
                    }
                }
            }
        }
        else if (npc.CurrentAction is ActionType.HoardSupplies or ActionType.LootSupplies)
        {
            npc.TargetX = Layout.SupermarketPoint.X;
            npc.TargetZ = Layout.SupermarketPoint.Z;
        }
    }

    private int FindReverseEdge(int fromNode, int toNode)
    {
        var outs = Roads.Nodes[toNode].OutgoingEdgeIds;
        for (int i = 0; i < outs.Count; i++)
        {
            if (Roads.Edges[outs[i]].ToNodeId == fromNode)
                return outs[i];
        }
        return -1;
    }

    /// <summary>
    /// 开放式自制武器/工具的实时物理抗灾结算：不限制任何工具名，按 5 维物理效果在世界中真实生效！
    /// </summary>
    private void StepCraftedTools(float dtSec)
    {
        float half = Config.MapSizeMeters * 0.48f;
        int res = Grid.Resolution;

        for (int i = 0; i < Agents.Count; i++)
        {
            var npc = Agents[i];
            var tool = npc.EquippedTool;
            if (!npc.IsAlive || tool == null) continue;

            // 阵营现场传授蓝图：当持有抗灾工具的 KOL 途中遇到空手的新入伙追随者（28m 内），免费配发一件防灾装备！
            if (npc.IsKol && tool.Durability > 0.35f)
            {
                _spatial.QueryRadius(npc, 28f, _neighborBuf);
                for (int ni = 0; ni < _neighborBuf.Count; ni++)
                {
                    var f = _neighborBuf[ni];
                    if (!f.IsAlive || f.FollowingKolId != npc.Id || f.EquippedTool != null) continue;
                    f.EquippedTool = tool.CloneForFollower();
                    f.PushMemory(ElapsedSimHours, $"与领袖 {npc.Name} 汇合，领到阵营自制装备【{tool.Name}】", 0.82f);
                    break;
                }
            }

            bool usedThisStep = false;

            // 1. 灭火阻燃效应：扑灭自身及周边 1 格烈火与浓烟，开辟安全防火通道
            if (tool.FireSuppression > 0.25f)
            {
                int cIdx = Grid.ToCellIndex(npc.X, npc.Z);
                if (Grid.FireIntensity[cIdx] > 0.14f || Grid.SmokeDensity[cIdx] > 0.35f)
                {
                    int cx = cIdx % res;
                    int cz = cIdx / res;
                    float power = tool.FireSuppression * 0.24f * dtSec;
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = cx + dx, nz = cz + dz;
                            if (nx < 0 || nx >= res || nz < 0 || nz >= res) continue;
                            int nIdx = nz * res + nx;
                            Grid.FireIntensity[nIdx] = MathF.Max(0f, Grid.FireIntensity[nIdx] - power);
                            Grid.SmokeDensity[nIdx] = MathF.Max(0f, Grid.SmokeDensity[nIdx] - power * 1.1f);
                        }
                    }
                    usedThisStep = true;
                }
            }

            // 2. 医疗防毒效应：在真实受伤（<0.88）、体内感染、或暴露于毒雾/异变场时主动防护并消耗耐久，满血无灾时不空烧工具！
            if (tool.MedicalProtection > 0.25f)
            {
                int mCell = Grid.ToCellIndex(npc.X, npc.Z);
                float localToxic = MathF.Max(Grid.AnomalyHazard[mCell], MathF.Max(Grid.PathogenDensity[mCell], Grid.SmokeDensity[mCell] * 0.7f));
                if (npc.Health < 0.88f)
                {
                    npc.Health = MathF.Min(1.0f, npc.Health + tool.MedicalProtection * 0.032f * dtSec);
                    usedThisStep = true;
                }
                else if (localToxic > 0.16f)
                {
                    // 在毒雾/孢子/粉尘中满血持续过滤空气，真实计入防护生效
                    usedThisStep = true;
                }
                if (npc.InfectionState == HealthInfectionState.Infected && _rng.NextDouble() < 0.05f * tool.MedicalProtection * dtSec)
                {
                    npc.InfectionState = HealthInfectionState.Recovered;
                    npc.PushMemory(ElapsedSimHours, $"依靠自制的【{tool.Name}】成功压制体内感染康复！", 0.90f);
                    usedThisStep = true;
                }
            }

            // 3. 武装防卫效应：遭遇近身丧尸主动反击击退甚至反杀（11.5m 警戒阻击半径）！
            if (tool.CombatPower > 0.25f && _aliveZombieIndices.Count > 0)
            {
                const float fightR2 = 11.5f * 11.5f;
                for (int zi = 0; zi < _aliveZombieIndices.Count; zi++)
                {
                    var z = Agents[_aliveZombieIndices[zi]];
                    if (!z.IsZombie) continue;
                    float dx = z.X - npc.X;
                    float dz = z.Z - npc.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 > fightR2) continue;

                    float d = MathF.Max(0.1f, MathF.Sqrt(d2));
                    float pushX = dx / d;
                    float pushZ = dz / d;
                    (z.X, z.Z) = Layout.PushOutOfBuildings(
                        Math.Clamp(z.X + pushX * 7.5f, -half, half),
                        Math.Clamp(z.Z + pushZ * 7.5f, -half, half), radius: 0.7f);

                    if (_rng.NextDouble() < 0.45f * tool.CombatPower)
                    {
                        z.IsZombie = false;
                        z.Health = 0f;
                        z.CurrentAction = ActionType.Dead;
                        z.CauseOfDeath = DeathCause.ChaosTrample;
                        npc.PushMemory(ElapsedSimHours, $"挥舞自制武器【{tool.Name}】果断反杀近身丧尸！", 0.92f);
                        PushWorldFeedEvent(
                            WorldFeedKind.Conflict,
                            "angry_fight",
                            $"⚔️ 激战：{npc.Occupation}{npc.Name} 挥舞自制【{tool.Name}】反杀近身丧尸！",
                            npc.Id, npc.X, npc.Z);
                    }
                    usedThisStep = true;
                    break;
                }
            }

            // 4. 加油/机动效应：遇到附近 18m 内没油抛锚的逃生车辆，现场应急加油重启！
            if (tool.MobilityUtility > 0.30f && npc.VehicleId == null)
            {
                for (int vIdx = 0; vIdx < Vehicles.Count; vIdx++)
                {
                    var v = Vehicles[vIdx];
                    if (!v.OutOfFuel || v.IsDestroyed) continue;
                    float d2 = (v.X - npc.X) * (v.X - npc.X) + (v.Z - npc.Z) * (v.Z - npc.Z);
                    if (d2 <= 324f)
                    {
                        v.Fuel = v.MaxFuel * (0.35f + 0.30f * tool.MobilityUtility);
                        v.OutOfFuel = false;
                        v.IsAbandoned = false;
                        v.StuckSeconds = 0f;
                        npc.PushMemory(ElapsedSimHours, $"用自制的【{tool.Name}】给抛锚逃生车现场加油重启！", 0.90f);
                        Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                            NewsAlertSeverity.Info,
                            $"⛽ 现场抢修：{npc.Occupation} {npc.Name} 用【{tool.Name}】给抛锚车辆补油重启，恢复车队突围！",
                            v.X, v.Z));
                        tool.Durability -= 0.40f;
                        usedThisStep = true;
                        break;
                    }
                }
            }

            if (usedThisStep)
            {
                // 按物理持续时间损耗耐久（0.0045/s ≈ 222 秒可持续工作，对应约 14.8 模拟小时而非 40 秒化灰），
                // 并以每累积 ~1 秒有效防护计 1 次有效使用（避免 20Hz 物理步刷出失真的“效800次”）
                tool.UseAccumSec += dtSec;
                if (tool.UsesCount == 0 || tool.UseAccumSec >= 1.0f)
                {
                    int inc = tool.UsesCount == 0 ? 1 : Math.Max(1, (int)tool.UseAccumSec);
                    tool.UseAccumSec = MathF.Max(0f, tool.UseAccumSec - inc);
                    tool.UsesCount += inc;
                    npc.ToolSavesCount += inc;
                    Kols.RecordToolSave();
                }

                tool.Durability -= 0.0045f * dtSec;
                if (tool.Durability <= 0f)
                {
                    npc.PushMemory(ElapsedSimHours, $"自制工具【{tool.Name}】经过长时间抗灾消耗已彻底损耗报废", 0.65f);
                    npc.EquippedTool = null;
                }
            }
        }
    }

    /// <summary>
    /// 开局挂载 CivilizationRelicBank 后，将前世未入库的最多 12 件物理遗物实体化到地图废墟原坐标，供新世代考古发掘
    /// </summary>
    public void LoadWorldRelicsFromBank()
    {
        ActiveWorldRelics.Clear();
        if (RelicBank == null) return;
        var worldRelics = RelicBank.PrepareWorldRelicsForNewGeneration();
        ActiveWorldRelics.AddRange(worldRelics);
    }

    /// <summary>
    /// 检查某 NPC 当前在物理世界中所能使用的合法留痕载体列表（严格物理前置条件校验）
    /// </summary>
    public List<RelicCarrierType> GetAvailableLegacyCarriers(NPCAgent npc)
    {
        var list = new List<RelicCarrierType>(4);
        if (!npc.IsAlive || npc.HasEscapedRegion || npc.HasCreatedRelicThisRun) return list;

        // 1. 原址刻字 / 随身遗物：零门槛，任何地点、重伤濒死均可立即刻录
        list.Add(RelicCarrierType.SiteInscription);

        // 2. 掩体密封盒 / 深层刻石：需身处自建防空洞/地下掩体或加固建筑（FortifyShelter）内
        bool inShelter = (npc.ShelteredInId is int shId && shId >= 0 && shId < BuiltShelters.Count && BuiltShelters[shId].IsOperational)
                         || npc.CurrentAction == ActionType.FortifyShelter;
        if (inShelter)
            list.Add(RelicCarrierType.ShelterCapsule);

        // 3. 循环无线电信标：需位于北山高地、通讯/资料馆枢纽附近，或持有电子/工程类工具或相关职业
        float dxLib = npc.X - Layout.LibraryPoint.X;
        float dzLib = npc.Z - Layout.LibraryPoint.Z;
        bool nearHighlandOrStation = npc.InSafeZone || npc.Z <= Layout.SafeZoneZ + 40f || (dxLib * dxLib + dzLib * dzLib <= 55f * 55f);
        bool hasRadioSkillOrTool = npc.Role == AgentRole.Engineer
            || npc.Occupation.Contains("通信", StringComparison.Ordinal)
            || npc.Occupation.Contains("电", StringComparison.Ordinal)
            || npc.Occupation.Contains("工程", StringComparison.Ordinal)
            || (npc.EquippedTool != null && (npc.EquippedTool.Name.Contains("电", StringComparison.Ordinal)
                                             || npc.EquippedTool.Name.Contains("信标", StringComparison.Ordinal)
                                             || npc.EquippedTool.Name.Contains("干扰", StringComparison.Ordinal)
                                             || npc.EquippedTool.MobilityUtility >= 0.45f));
        if (nearHighlandOrStation || hasRadioSkillOrTool)
            list.Add(RelicCarrierType.RadioBeacon);

        // 4. 托付手记 / 遗言：需身边 15m 内有其他存活 NPC
        if (FindBestEntrustTarget(npc, preferredTargetId: null) != null)
            list.Add(RelicCarrierType.EntrustedNote);

        return list;
    }

    private NPCAgent? FindBestEntrustTarget(NPCAgent npc, int? preferredTargetId)
    {
        const float maxR2 = 15f * 15f;
        if (preferredTargetId is int pid && pid >= 0 && pid < Agents.Count && pid != npc.Id)
        {
            var pref = Agents[pid];
            if (pref.IsAlive && !pref.HasEscapedRegion)
            {
                float dx = pref.X - npc.X;
                float dz = pref.Z - npc.Z;
                if (dx * dx + dz * dz <= maxR2) return pref;
            }
        }

        NPCAgent? best = null;
        float bestScore = float.MinValue;
        for (int i = 0; i < Agents.Count; i++)
        {
            var other = Agents[i];
            if (!other.IsAlive || other.HasEscapedRegion || other.Id == npc.Id) continue;
            float dx = other.X - npc.X;
            float dz = other.Z - npc.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 > maxR2) continue;

            // 优先倾向已登机即将乘机逃离、正在逃离、驾车或血量更健康的同伴
            float score = other.Health * 100f
                        + (other.IsBoardedEvacAircraft ? 120f : 0f)
                        + (other.VehicleId != null ? 60f : 0f)
                        + (other.CurrentAction is ActionType.Evacuate or ActionType.FleeDanger ? 40f : 0f)
                        - MathF.Sqrt(d2);
            if (score > bestScore)
            {
                bestScore = score;
                best = other;
            }
        }
        return best;
    }

    /// <summary>
    /// 执行 NPC 自主发起的物理留痕行动：严格校验 4 类载体前置条件并施加真实机会成本（暂停移动 + 消耗体力/口粮）
    /// </summary>
    public bool ApplyNpcLegacyAction(NPCAgent npc, LegacyActionOrder order)
    {
        if (!npc.IsAlive || npc.HasEscapedRegion || npc.HasCreatedRelicThisRun) return false;
        if (string.IsNullOrWhiteSpace(order.Message)) return false;

        var available = GetAvailableLegacyCarriers(npc);
        if (!available.Contains(order.CarrierType)) return false;

        NPCAgent? trustee = null;
        if (order.CarrierType == RelicCarrierType.EntrustedNote)
        {
            trustee = FindBestEntrustTarget(npc, order.EntrustTargetNpcId);
            if (trustee == null) return false;
        }

        string msg = order.Message.Trim();
        if (msg.Length > 120) msg = msg[..120];

        // 真实机会成本：执行留痕期间暂停移动逃生 + 消耗体力/健康与口粮（密封盒耗时最长，原址刻字最短）
        float lockSec = order.CarrierType switch
        {
            RelicCarrierType.ShelterCapsule => 10.0f,
            RelicCarrierType.RadioBeacon => 7.0f,
            RelicCarrierType.EntrustedNote => 4.0f,
            _ => 3.0f
        };
        float healthCost = order.CarrierType switch
        {
            RelicCarrierType.ShelterCapsule => 0.08f,
            RelicCarrierType.RadioBeacon => 0.06f,
            RelicCarrierType.EntrustedNote => 0.03f,
            _ => 0.04f
        };
        float foodCost = lockSec * 0.015f;

        npc.LegacyActionLockTimer = MathF.Max(npc.LegacyActionLockTimer, lockSec);
        npc.Health = MathF.Max(0.05f, npc.Health - healthCost);
        npc.SuppliesDays = MathF.Max(0f, npc.SuppliesDays - foodCost);
        npc.HasCreatedRelicThisRun = true;

        string relicId = $"R{GenerationNumber}_{CurrentRunCreatedRelics.Count + 1}";
        var relic = new CivilizationRelic
        {
            Id = relicId,
            OriginGeneration = GenerationNumber,
            OriginDisasterTitle = GetDisasterSummary(),
            AuthorName = npc.Name,
            AuthorRole = npc.Occupation,
            CarrierType = order.CarrierType,
            X = trustee != null ? trustee.X : npc.X,
            Z = trustee != null ? trustee.Z : npc.Z,
            RawMessage = msg,
            RenderedMessage = msg,
            Integrity = 1.0f,
            CreatedAtSimHour = ElapsedSimHours,
            AgeGenerations = 0,
            IsCatalogedInArchive = false,
            DiscoveredByCurrentGen = true,
            EntrustedNpcId = trustee?.Id,
            CreatedInCurrentRun = true
        };

        CurrentRunCreatedRelics.Add(relic);
        ActiveWorldRelics.Add(relic);

        string carrierLabel = relic.GetCarrierLabel();
        if (trustee != null)
        {
            npc.PushMemory(ElapsedSimHours, $"将亲笔遗言托付给 {trustee.Occupation}{trustee.Name} 带出灾区", 0.96f);
            trustee.PushMemory(ElapsedSimHours, $"郑重接过 {npc.Occupation}{npc.Name} 托付的手记：「{(msg.Length > 36 ? msg[..36] + "…" : msg)}」", 0.96f);
            RecordTimelineStep("文明火种", $"{npc.Occupation}{npc.Name}将手记托付给{trustee.Occupation}{trustee.Name}");
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "medic_heart",
                $"🕯️ 托付火种：{npc.Occupation}{npc.Name} 将遗言手记郑重托付给 {trustee.Occupation}{trustee.Name}！",
                npc.Id, npc.X, npc.Z);
        }
        else
        {
            npc.PushMemory(ElapsedSimHours, $"在绝境中以【{carrierLabel}】封存人类记录（暂停移动{lockSec:F0}s）", 0.96f);
            RecordTimelineStep("文明火种", $"{npc.Occupation}{npc.Name}以【{carrierLabel}】封存末日留痕");
            PushWorldFeedEvent(
                WorldFeedKind.Milestone,
                "craft_idea",
                $"🕯️ 末日留痕：{npc.Occupation}{npc.Name} 停下脚步以【{carrierLabel}】刻录存在与警示！",
                npc.Id, npc.X, npc.Z);
        }

        return true;
    }

    /// <summary>
    /// 采样物理遗物所处网格的四维灾场峰值（火热、毒蚀、电磁、动能/塌陷） + 新世代 NPC 实地考古发掘与送馆归档
    /// </summary>
    private void StepRelicExposureAndDiscovery(float dtSec)
    {
        if (ActiveWorldRelics.Count == 0 && CurrentRunCreatedRelics.Count == 0) return;
        _relicStepTimerSec += dtSec;
        if (_relicStepTimerSec < 1.0f) return;
        _relicStepTimerSec = 0f;

        // 1. 识别本局活跃灾难的物理维度特征（用于将 AnomalyHazard 精准映射到热/毒/EMP/动能塌陷）
        string disSummary = GetDisasterSummary();
        bool hasEmpFeature = disSummary.Contains("EMP", StringComparison.OrdinalIgnoreCase)
                          || disSummary.Contains("雷暴", StringComparison.Ordinal)
                          || disSummary.Contains("电磁", StringComparison.Ordinal)
                          || disSummary.Contains("外星", StringComparison.Ordinal)
                          || disSummary.Contains("轨道", StringComparison.Ordinal)
                          || disSummary.Contains("磁", StringComparison.Ordinal);
        bool hasKineticFeature = disSummary.Contains("塌陷", StringComparison.Ordinal)
                              || disSummary.Contains("地裂", StringComparison.Ordinal)
                              || disSummary.Contains("地震", StringComparison.Ordinal)
                              || disSummary.Contains("轰炸", StringComparison.Ordinal)
                              || disSummary.Contains("战争", StringComparison.Ordinal)
                              || disSummary.Contains("熔岩", StringComparison.Ordinal)
                              || disSummary.Contains("陨石", StringComparison.Ordinal)
                              || disSummary.Contains("裂渊", StringComparison.Ordinal)
                              || disSummary.Contains("陷城", StringComparison.Ordinal);
        bool hasHeatFeature = disSummary.Contains("火", StringComparison.Ordinal)
                           || disSummary.Contains("熔", StringComparison.Ordinal)
                           || disSummary.Contains("热", StringComparison.Ordinal)
                           || disSummary.Contains("焚", StringComparison.Ordinal);

        // 2. 持续追踪本世新创建遗物的四维物理受灾峰值 & 托付手记受托人位置
        for (int i = 0; i < CurrentRunCreatedRelics.Count; i++)
        {
            var r = CurrentRunCreatedRelics[i];
            if (r.CarrierType == RelicCarrierType.EntrustedNote && r.EntrustedNpcId is int eid && eid >= 0 && eid < Agents.Count)
            {
                var trustee = Agents[eid];
                if (trustee.IsAlive || trustee.HasEscapedRegion)
                {
                    r.X = trustee.X;
                    r.Z = trustee.Z;
                    continue; // 受托人仍存活并随身护送，尚未掉落受灾
                }
                if (!r.EntrustedCarrierDropped)
                {
                    r.EntrustedCarrierDropped = true;
                    r.X = trustee.X;
                    r.Z = trustee.Z;
                }
            }

            int idx = Grid.ToCellIndex(r.X, r.Z);
            float fire = Grid.FireIntensity[idx];
            float pathogen = Grid.PathogenDensity[idx];
            float anomaly = Grid.AnomalyHazard[idx];

            float heat = MathF.Max(fire, hasHeatFeature ? anomaly : anomaly * 0.25f);
            float tox = MathF.Max(pathogen, (!hasEmpFeature && !hasKineticFeature && !hasHeatFeature) ? anomaly : anomaly * 0.45f);
            float emp = hasEmpFeature ? anomaly : 0f;
            float kin = hasKineticFeature ? MathF.Max(anomaly, fire * 0.45f) : (fire > 0.75f ? fire * 0.35f : 0f);

            r.Exposure.RecordSample(heat, tox, emp, kin);
        }

        // 3. 跨世代实地考古发掘：新世代存活 NPC 经过前世遗留的未发掘物理遗物 18m 内（或电台信标 55m 内）触发发掘
        for (int rIdx = 0; rIdx < ActiveWorldRelics.Count; rIdx++)
        {
            var relic = ActiveWorldRelics[rIdx];
            if (relic.CreatedInCurrentRun || relic.IsCatalogedInArchive) continue;

            float detectR = relic.CarrierType == RelicCarrierType.RadioBeacon && relic.IsReadable ? 55f : 18f;
            float detectR2 = detectR * detectR;

            for (int aIdx = 0; aIdx < Agents.Count; aIdx++)
            {
                var npc = Agents[aIdx];
                if (!npc.IsAlive || npc.HasEscapedRegion || npc.VehicleId != null) continue;
                if (npc.DiscoveredRelicIds.Contains(relic.Id)) continue;

                float dx = npc.X - relic.X;
                float dz = npc.Z - relic.Z;
                if (dx * dx + dz * dz > detectR2) continue;

                // 无线电信标远距截获（>18m）需位于高地或具备电子/工程工具/专业
                if (relic.CarrierType == RelicCarrierType.RadioBeacon && dx * dx + dz * dz > 18f * 18f)
                {
                    bool canReceiveRadio = npc.InSafeZone
                        || npc.Role == AgentRole.Engineer
                        || npc.Occupation.Contains("通信", StringComparison.Ordinal)
                        || npc.Occupation.Contains("电", StringComparison.Ordinal)
                        || (npc.EquippedTool != null && (npc.EquippedTool.Name.Contains("电", StringComparison.Ordinal) || npc.EquippedTool.MobilityUtility >= 0.4f));
                    if (!canReceiveRadio) continue;
                }

                npc.DiscoveredRelicIds.Add(relic.Id);
                bool firstTimeThisGen = !relic.DiscoveredByCurrentGen;
                relic.DiscoveredByCurrentGen = true;

                // 严格隔离：前世考古遗物只写入个人记忆（绝不写入 CrisisPlan.DiscoveredClues 或 KnownClues！）
                if (relic.IsReadable)
                {
                    string excerpt = relic.RenderedMessage.Length > 52 ? relic.RenderedMessage[..52] + "…" : relic.RenderedMessage;
                    npc.PushMemory(
                        ElapsedSimHours,
                        $"[考古发掘·第{relic.OriginGeneration}世{relic.GetCarrierLabel()}] 发现{relic.AuthorRole}{relic.AuthorName}遗言({relic.Integrity * 100f:F0}%)：「{excerpt}」",
                        0.95f);
                    if (!npc.CarriedRelicIdsForArchive.Contains(relic.Id))
                        npc.CarriedRelicIdsForArchive.Add(relic.Id);

                    if (firstTimeThisGen)
                    {
                        RecordTimelineStep("考古发掘", $"{npc.Occupation}{npc.Name}发掘出第{relic.OriginGeneration}世【{relic.GetCarrierLabel()}】({relic.Integrity * 100f:F0}%)");
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "craft_idea",
                            $"🏺 跨世考古：{npc.Occupation}{npc.Name} 发现第{relic.OriginGeneration}世 {relic.AuthorName} 留下的【{relic.GetCarrierLabel()}】({relic.Integrity * 100f:F0}%)！",
                            npc.Id, relic.X, relic.Z);
                    }
                }
                else
                {
                    string remnant = string.IsNullOrWhiteSpace(relic.DestructionNote)
                        ? "一处已被灾难彻底抹平的无字残骸，读不出任何信息"
                        : relic.DestructionNote;
                    npc.PushMemory(
                        ElapsedSimHours,
                        $"[考古残骸·第{relic.OriginGeneration}世] 发现{remnant}",
                        0.82f);

                    if (firstTimeThisGen)
                    {
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "skeptic_eye",
                            $"🪦 无字残骸：{npc.Occupation}{npc.Name} 在废墟中发现第{relic.OriginGeneration}世彻底损毁的遗物残骸（{remnant}）",
                            npc.Id, relic.X, relic.Z);
                    }
                }
            }
        }

        // 4. 若携带了实地发掘出的可读前世遗物的 NPC 亲自走进城市资料馆（28m 内），将其正式归档入库供后续世代查阅！
        if (RelicBank != null)
        {
            for (int aIdx = 0; aIdx < Agents.Count; aIdx++)
            {
                var npc = Agents[aIdx];
                if (!npc.IsAlive || npc.CarriedRelicIdsForArchive.Count == 0) continue;
                float dx = npc.X - Layout.LibraryPoint.X;
                float dz = npc.Z - Layout.LibraryPoint.Z;
                if (dx * dx + dz * dz > 28f * 28f) continue;

                for (int c = npc.CarriedRelicIdsForArchive.Count - 1; c >= 0; c--)
                {
                    string rid = npc.CarriedRelicIdsForArchive[c];
                    if (RelicBank.TryCatalogDiscoveredRelic(rid))
                    {
                        npc.PushMemory(ElapsedSimHours, $"将发掘到的前世遗物[{rid}]正式送入城市资料馆归档留存", 0.94f);
                        PushWorldFeedEvent(
                            WorldFeedKind.Milestone,
                            "salute_rally",
                            $"📜 遗物入馆：{npc.Occupation}{npc.Name} 将发掘到的前世遗物[{rid}]正式归档入城市资料馆！",
                            npc.Id, Layout.LibraryPoint.X, Layout.LibraryPoint.Z);
                    }
                    npc.CarriedRelicIdsForArchive.RemoveAt(c);
                }
            }
        }
    }

    /// <summary>
    /// 按 AI 自选遗物编号（或最新入库遗物）在城市资料馆借阅世界内真实传世记录（彻底切断上帝战报通道！）
    /// </summary>
    public bool TryStudyAtArchiveLibrary(NPCAgent npc, bool bypassDistanceCheck = false)
    {
        if (RelicBank == null || RelicBank.CatalogedCount == 0 || !npc.IsAlive) return false;
        if (!bypassDistanceCheck)
        {
            float dx = npc.X - Layout.LibraryPoint.X;
            float dz = npc.Z - Layout.LibraryPoint.Z;
            bool explicitlyHeadingLibrary = npc.AiTargetIntent == "library"
                || (npc.MovePlan is { Mode: MoveMode.GotoLandmark } mp && mp.Landmark.Equals("library", StringComparison.OrdinalIgnoreCase));
            float radius = explicitlyHeadingLibrary ? 42f : 26f;
            if (dx * dx + dz * dz > radius * radius) return false;
        }

        string requestedCode = npc.RequestedStudyCaseCode;
        if (!RelicBank.TryBorrowCatalogedRelic(requestedCode, out string code, out string title, out string brief))
            return false;

        npc.HasStudiedArchive = true;
        npc.StudiedArchiveCode = code;
        npc.StudiedArchiveTitle = title;
        npc.StudiedArchiveBrief = brief;
        npc.PendingArchiveDigestText = brief;
        npc.RequestedStudyCaseCode = string.Empty;
        npc.ArchiveStudyCount++;
        npc.ArchiveStudyPendingAiDigest = true;
        ArchiveStudiesThisRun++;

        // 仅在记忆栏写极简借阅记录，绝不把整卷原文复制进 Memories 防止二次撑大上下文！
        npc.PushMemory(ElapsedSimHours, $"在城市资料馆翻阅前世传世遗物[{code}]《{title}》准备消化心得", 0.92f);
        RecordTimelineStep("资料馆学习", $"{npc.Occupation}{npc.Name}借阅前世遗物[{code}]《{title}》");
        PushWorldFeedEvent(
            WorldFeedKind.Milestone,
            "craft_idea",
            $"📚 进馆研读：{npc.Occupation}{npc.Name} 查阅前世真实遗物[{code}]《{title}》",
            npc.Id, Layout.LibraryPoint.X, Layout.LibraryPoint.Z);

        if (ArchiveStudiesThisRun <= 6)
        {
            Grid.PendingNewsAlerts.Add(new NewsAlertEvent(
                NewsAlertSeverity.Info,
                $"📚 资料馆研读：{npc.Occupation} {npc.Name} 正在研读前世传世记录 [{code}]《{title}》！",
                Layout.LibraryPoint.X, Layout.LibraryPoint.Z));
        }
        return true;
    }

    /// <summary>
    /// 将 AI 读完某卷资料后提炼出的「个人学习心得」正式内化，并立刻清空 PendingArchiveDigestText 卸卷释放上下文！
    /// </summary>
    public bool ApplyNpcStudyInsight(NPCAgent npc, string? insight)
    {
        if (!npc.IsAlive) return false;

        string sourceCode = string.IsNullOrWhiteSpace(npc.StudiedArchiveCode) ? "馆藏" : npc.StudiedArchiveCode;
        // 无论是否产出新心得，只要经历过本次消化思考就立即卸下原卷正文，确保 O(1) 上下文绝不滞留膨胀！
        npc.PendingArchiveDigestText = string.Empty;
        npc.ArchiveStudyPendingAiDigest = false;

        if (string.IsNullOrWhiteSpace(insight)) return false;
        string clean = insight.Trim();
        if (clean.Length > 36) clean = clean[..36];

        // 洁净过滤：阻断将个人即时私事独白（如“我快饿死了得去找XX求粮”）当成可传授的公共抗灾心得复读污染全城
        if (IsEphemeralPersonalStatusText(clean))
            return false;

        if (!npc.PushPersonalInsight(clean, replaceIfSimilar: true)) return false;

        npc.PushMemory(ElapsedSimHours, $"[学习心得·{sourceCode}] {clean}", 0.94f);
        PushWorldFeedEvent(
            WorldFeedKind.Milestone,
            "craft_idea",
            $"💡 研读心得：{npc.Occupation}{npc.Name} 消化[{sourceCode}]悟出：「{clean}」",
            npc.Id, npc.X, npc.Z);
        return true;
    }

    /// <summary>
    /// 识别明显属于第一人称瞬时个人私事状态（缺粮求援/个人路线吐槽）的文本，防止被误当作客观规律全城复读传授
    /// </summary>
    public static bool IsEphemeralPersonalStatusText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string[] personalMarkers =
        {
            "我快饿死", "我只有", "我粮", "粮仅", "得去", "我得", "我先去", "我要去",
            "找谁求粮", "求粮", "我撑不住", "先去超市"
        };
        for (int i = 0; i < personalMarkers.Length; i++)
            if (text.Contains(personalMarkers[i], StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 知识传授网络：老师将自己消化出的抗灾学习心得传授给另一位同伴（支持 AI 主动 teachNpcId 指定或街头 18m 面对面自动传授）
    /// </summary>
    public bool ApplyKnowledgeTeaching(NPCAgent teacher, NPCAgent student, string? customInsight = null, bool viaFaceToFace = false)
    {
        if (!teacher.IsAlive || !student.IsAlive || teacher.Id == student.Id) return false;

        string rawInsight = !string.IsNullOrWhiteSpace(customInsight)
            ? customInsight.Trim()
            : (teacher.PersonalInsights.Count > 0 ? teacher.PersonalInsights[0] : string.Empty);
        if (string.IsNullOrWhiteSpace(rawInsight) || IsEphemeralPersonalStatusText(rawInsight)) return false;

        if (rawInsight.Length > 36) rawInsight = rawInsight[..36];

        // 街头擦肩自动面授节制规则（防止前世单句旧模因病毒式洗脑全城并强行挤掉他人的新心得）：
        // 1) 不强行顶掉已满 2/2 槽位学员的现有心得（仅 AI 主动点名 teachNpcId 或学员亲赴资料馆时才允许 FIFO 覆写新陈代谢）；
        // 2) 同一相似模因在本轮通过街头擦肩自动传授最多扩散 6 次（AI 主动点名 teachNpcId 不受此限）。
        int matchedMemeIdx = -1;
        if (viaFaceToFace)
        {
            if (student.PersonalInsights.Count >= 2)
                return false;

            for (int m = 0; m < _faceTeachMemeCounts.Count; m++)
            {
                if (NPCAgent.AreInsightsTooSimilar(_faceTeachMemeCounts[m].Text, rawInsight))
                {
                    matchedMemeIdx = m;
                    if (_faceTeachMemeCounts[m].Count >= 6)
                        return false;
                    break;
                }
            }
        }

        // 若学员尚未掌握相似心得，正式录入其 PersonalInsights（硬上限 2 条；满 2 条时主动传授按 FIFO 顶掉最旧一条）
        if (!student.PushPersonalInsight(rawInsight, replaceIfSimilar: false))
            return false;

        if (viaFaceToFace)
        {
            if (matchedMemeIdx >= 0)
                _faceTeachMemeCounts[matchedMemeIdx] = (_faceTeachMemeCounts[matchedMemeIdx].Text, _faceTeachMemeCounts[matchedMemeIdx].Count + 1);
            else
                _faceTeachMemeCounts.Add((rawInsight, 1));
        }

        teacher.TimesTaughtOthers++;
        KnowledgeTeachingsThisRun++;

        string modeTag = viaFaceToFace ? "街头面授" : "主动传授";
        teacher.PushMemory(ElapsedSimHours, $"向 {student.Occupation}{student.Name} {modeTag}了抗灾心得", 0.84f);
        student.PushMemory(ElapsedSimHours, $"向 {teacher.Occupation}{teacher.Name} 学到心得：「{rawInsight}」", 0.92f);

        if (KnowledgeTeachingsThisRun <= 8)
            RecordTimelineStep("知识传授", $"{teacher.Occupation}{teacher.Name}向{student.Occupation}{student.Name}传授心得「{rawInsight}」");

        // 街头自动面授播报适度节流防刷屏；AI 主动点名传授每次必播
        if (!viaFaceToFace || _teachFeedBroadcastCount < 4 || ElapsedSimHours - _lastTeachFeedSimHour >= 2.0f)
        {
            if (viaFaceToFace)
            {
                _teachFeedBroadcastCount++;
                _lastTeachFeedSimHour = ElapsedSimHours;
            }
            PushWorldFeedEvent(
                WorldFeedKind.Alliance,
                "craft_idea",
                $"🎓 知识传授：{teacher.Occupation}{teacher.Name} 向 {student.Occupation}{student.Name} 传授心得：「{rawInsight}」",
                teacher.Id, teacher.X, teacher.Z);
        }
        return true;
    }

    private void TryFinalizeArchive()
    {
        if (LastArchiveOutcome != null || LastGenerationMetric != null || LastRelicSettlement != null) return;
        var report = GenerateReport();
        if (ArchiveLibrary != null)
            LastArchiveOutcome = ArchiveLibrary.TryArchiveRun(report, TimelineLog);
        if (LineageStore != null)
            LastGenerationMetric = LineageStore.RecordCompletedRun(this, report);
        if (RelicBank != null)
            LastRelicSettlement = RelicBank.SettleCompletedRun(
                GenerationNumber,
                GetDisasterSummary(),
                Agents,
                CurrentRunCreatedRelics,
                Config.Seed);
    }

    /// <summary>
    /// 实时检测全城新增遇难与尸变：100% 零遗漏播报精确死因与地点至底部广场和 AI 感知通道
    /// </summary>
    private void DetectAndBroadcastDeaths()
    {
        for (int i = 0; i < Agents.Count && i < _wasAlive.Length; i++)
        {
            var a = Agents[i];
            if (_wasAlive[i] && !a.IsAlive)
            {
                _wasAlive[i] = false;
                string loc = a.InSafeZone ? "北山安全区" : "城区";
                string factionTag = a.IsKol
                    ? $"[👑{KolSystem.GetKolDoctrineTitle(a)}领袖]"
                    : (a.FollowingKolId is int kid && kid >= 0 && kid < Agents.Count ? $"[{Agents[kid].Name}阵营]" : string.Empty);

                if (a.IsZombie)
                {
                    PushWorldFeedEvent(
                        WorldFeedKind.Death,
                        "skull_danger",
                        $"🧟 尸变：{a.Occupation}{a.Name}{factionTag} 在{loc}被咬转化为丧尸，威胁周边！",
                        a.Id, a.X, a.Z);
                }
                else
                {
                    string causeLabel = a.CauseOfDeath == DeathCause.DynamicAnomaly && !string.IsNullOrWhiteSpace(a.CustomDeathCauseLabel)
                        ? a.CustomDeathCauseLabel
                        : SurvivalReport.GetDeathCauseLabel(a.CauseOfDeath);
                    PushWorldFeedEvent(
                        WorldFeedKind.Death,
                        "skull_danger",
                        $"☠️ 遇难：{a.Occupation}{a.Name}{factionTag} 在{loc}因【{causeLabel}】身亡！",
                        a.Id, a.X, a.Z);
                }
            }
        }
    }

    /// <summary>
    /// 真实抢粮冲突结算：当选择 LootSupplies 的掠夺者近身遇到携带余粮的非同阵营/非盟友市民时爆发资源争斗
    /// </summary>
    private void StepLootConflicts(float dtSec)
    {
        _lootConflictTimerSec += dtSec;
        if (_lootConflictTimerSec < 4.5f) return;
        _lootConflictTimerSec = 0f;

        for (int i = 0; i < Agents.Count; i++)
        {
            var looter = Agents[i];
            // 物理随身负重上限：单人随身口粮已达 12 天（背包已满）时不再反复疯狂白嫖抢粮
            if (!looter.IsAlive || looter.CurrentAction != ActionType.LootSupplies || looter.VehicleId != null || looter.SuppliesDays >= 12.0f) continue;

            _spatial.QueryRadius(looter, 12f, _neighborBuf);
            for (int j = 0; j < _neighborBuf.Count; j++)
            {
                var victim = _neighborBuf[j];
                if (!victim.IsAlive || victim.Id == looter.Id || victim.VehicleId != null || victim.SuppliesDays < 1.0f) continue;

                // 不抢同阵营或盟友
                if (looter.FollowingKolId != null && looter.FollowingKolId == victim.FollowingKolId) continue;
                if (looter.IsKol && victim.FollowingKolId == looter.Id) continue;
                if (victim.IsKol && looter.FollowingKolId == victim.Id) continue;

                // 若受害者持有强近战防卫武器，或自身体格明显比掠夺者强壮，可能成功击退掠夺者！
                float strAdvantage = victim.PhysicalStrength - looter.PhysicalStrength;
                bool repelledByWeapon = victim.EquippedTool != null && victim.EquippedTool.CombatPower >= 0.45f && _rng.NextDouble() < 0.60;
                bool repelledByStrength = !repelledByWeapon && strAdvantage >= 0.18f && _rng.NextDouble() < Math.Clamp(0.28 + strAdvantage * 0.75, 0.20, 0.62);

                if (repelledByWeapon)
                {
                    looter.Health = MathF.Max(0.15f, looter.Health - looter.ScaleIncomingDamage(0.12f));
                    looter.PushMemory(ElapsedSimHours, $"试图强抢 {victim.Name} 口粮，被对方【{victim.EquippedTool!.Name}】打退！", 0.85f);
                    victim.PushMemory(ElapsedSimHours, $"用自制【{victim.EquippedTool.Name}】击退了企图抢粮的 {looter.Name}！", 0.88f);
                    PushWorldFeedEvent(
                        WorldFeedKind.Conflict,
                        "angry_fight",
                        $"⚔️ 抢粮反击：{looter.Occupation}{looter.Name} 试图强抢 {victim.Name}，被对方【{victim.EquippedTool.Name}】击退！",
                        victim.Id, victim.X, victim.Z);
                }
                else if (repelledByStrength)
                {
                    looter.Health = MathF.Max(0.15f, looter.Health - looter.ScaleIncomingDamage(0.08f));
                    looter.PushMemory(ElapsedSimHours, $"试图强抢体格强壮的 {victim.Name} 口粮，反被推倒击退！", 0.84f);
                    victim.PushMemory(ElapsedSimHours, $"凭借体格优势徒手推开了企图抢粮的 {looter.Name}！", 0.86f);
                    PushWorldFeedEvent(
                        WorldFeedKind.Conflict,
                        "angry_fight",
                        $"⚔️ 徒手击退：{victim.Occupation}{victim.Name}({victim.GetDemographicShortTag()}) 凭体格优势推开了抢粮的 {looter.Name}！",
                        victim.Id, victim.X, victim.Z);
                }
                else
                {
                    float stolen = MathF.Min(0.65f, victim.SuppliesDays * 0.40f);
                    victim.SuppliesDays = MathF.Max(0f, victim.SuppliesDays - stolen);
                    looter.SuppliesDays += stolen;
                    victim.Panic = Math.Clamp(victim.Panic + 0.25f, 0f, 1f);
                    victim.Health = MathF.Max(0.10f, victim.Health - victim.ScaleIncomingDamage(0.08f));
                    looter.PushMemory(ElapsedSimHours, $"趁乱从 {victim.Occupation}{victim.Name} 手中强抢了 {stolen:F1} 天口粮！", 0.86f);
                    victim.PushMemory(ElapsedSimHours, $"遭 {looter.Occupation}{looter.Name} 趁乱暴力抢走 {stolen:F1} 天口粮！", 0.90f);
                    if (_rng.NextDouble() < 0.45 && !victim.IsBleeding)
                        InflictBleeding(victim, 0.45f, $"遭 {looter.Name} 暴力抢粮推搡割伤");
                    PushWorldFeedEvent(
                        WorldFeedKind.Conflict,
                        "knife_betray",
                        $"⚔️ 抢粮冲突：{looter.Occupation}{looter.Name} 暴力抢走 {victim.Occupation}{victim.Name} {stolen:F1}天口粮！",
                        looter.Id, looter.X, looter.Z);
                }
                break;
            }
        }
    }

    private void EnforceZombieBuildingCollision()
    {
        for (int i = 0; i < Agents.Count; i++)
        {
            var a = Agents[i];
            if (!a.IsZombie) continue;
            (a.X, a.Z) = Layout.PushOutOfBuildings(a.X, a.Z, radius: 0.7f);
        }
    }

    public SurvivalReport GenerateReport()
    {
        string disasterSummary = Disasters.Count > 0
            ? string.Join(" + ", Disasters.Select(d => d.Name))
            : "未知灾难";

        return SurvivalReportGenerator.Build(
            Config.Seed,
            EndState,
            disasterSummary,
            ElapsedSimHours,
            Agents,
            Roads,
            Kols,
            _tickCount > 0 ? _totalTickMs / _tickCount : 0,
            CrisisPlan,
            BuiltShelters);
    }
}
